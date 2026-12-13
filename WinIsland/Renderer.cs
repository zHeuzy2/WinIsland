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
    void PasteCalendarUrl();
    void DisconnectCalendar();
    void SetCalendarReminders(bool enabled);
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
public sealed class Renderer
{
    private readonly AppState _state;
    private readonly IIslandActions _act;

    private readonly SKTypeface _display;     // headings & numbers
    private readonly SKTypeface _displayBold;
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
        float shoulder = attached ? (11 + 9 * e) * S * (1 + 1.4f * goo) : 0;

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
        if (ca > 0.01f)
        {
            var crect = new SKRect(rect.MidX - compactSize.Width / 2f, rect.Top,
                rect.MidX + compactSize.Width / 2f, rect.Top + compactSize.Height);
            float s = Math.Clamp(rect.Width / compactSize.Width, 0.6f, 1.7f);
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
            float navH = Layout.NavH * S;
            var erect = new SKRect(rect.MidX - expandedSize.Width / 2f, rect.Top,
                rect.MidX + expandedSize.Width / 2f, rect.Top + expandedSize.Height);
            var body = new SKRect(erect.Left, erect.Top, erect.Right, erect.Bottom - navH);
            float s = Math.Clamp(rect.Width / expandedSize.Width, 0.4f, 1.08f);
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
            BeginLayer(ea, 0, new SKRect(rect.Left, rect.Bottom - navH, rect.Right, rect.Bottom));
            DrawNav(new SKRect(rect.Left, rect.Bottom - navH, rect.Right, rect.Bottom));
            canvas.Restore();
        }

        canvas.Restore(); // pill clip

        DrawToast(rect);
        PruneAnimations();
    }

    private void DrawView(SKRect b)
    {
        switch (_state.View)
        {
            case ViewKind.Music: DrawMusic(b); break;
            case ViewKind.Timer: DrawTimer(b); break;
            case ViewKind.Camera: DrawCamera(b); break;
            case ViewKind.Tasks: DrawTasks(b); break;
            case ViewKind.Agenda: DrawAgenda(b); break;
            case ViewKind.Monitor: DrawMonitor(b); break;
            case ViewKind.Clipboard: DrawClipboard(b); break;
            case ViewKind.Settings: DrawSettings(b); break;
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
            _c.DrawImage(_bodyImage, 0, 0);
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
                _c.DrawImage(_bodyImage, 0, 0);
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

        if (hasMusic) { CompactMusic(r, media); return; }
        if (_state.TimerRunning) { CompactTimer(r); return; }
        var ev = Layout.UpcomingEvent(_state);
        if (ev != null) { CompactEvent(r, ev); return; }
        CompactIdle(r);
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
        else
        {
            blockW = Waveform(rightEdge, midY, media.IsPlaying, _theme, 1f, "wf");
        }

        float x0 = ar.Right + 10 * S, x1 = rightEdge - blockW - 10 * S;
        float tt = EaseOut(TextT);
        float outA = 1 - Clamp01(tt * 2.2f), inA = Clamp01((tt - 0.2f) / 0.8f);
        if (outA > 0 && !string.IsNullOrEmpty(_prevMedia.Title))
            Marquee(_prevMedia.Title, x0, x1, Base(midY, 12.5f) - 9 * S * tt, _textSemi, 12.5f * S,
                Fade(Fg, outA), run: false);
        var col = media.IsPlaying ? Fg : Fg2;
        Marquee(media.Title, x0, x1, Base(midY, 12.5f) + 9 * S * (1 - tt), _textSemi, 12.5f * S,
            Fade(col, inA), run: media.IsPlaying && tt >= 1);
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
        _animating = true;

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
            float v = Anim($"{key}.{i}", target, playing ? 24 : 9);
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
        if (alert.Image != null && alert.Progress == null) { NowPlayingAlert(r, alert); return; }

        float box = 38 * S;
        float left = r.Left + 12 * S;
        var ir = new SKRect(left, r.MidY - box / 2, left + box, r.MidY + box / 2);

        if (alert.Image != null) DrawRoundImage(alert.Image, ir, 11 * S);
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
        ViewKind.Settings => "\uE713",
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

        // ---- hero artwork: fills the body height on the left ----
        float pad = 16 * S;
        float artSize = b.Height - pad * 2;
        var ar = new SKRect(b.Left + pad, b.Top + pad, b.Left + pad + artSize, b.Top + pad + artSize);
        float artR = 12 * S;

        using (var shp = new SKPath())
        {
            shp.AddRoundRect(new SKRect(ar.Left + 6 * S, ar.Top + 10 * S, ar.Right - 6 * S, ar.Bottom + 8 * S), artR, artR);
            SoftShadow(shp, new SKColor(0, 0, 0, 130), 12 * S, 0, "art");
        }

        // Artwork shrinks a little while paused, like Apple Music.
        float playing = Anim("music.playing", has && media.IsPlaying ? 1 : 0, 9);
        float inset = (1 - playing) * 7 * S;
        var shown = SKRect.Inflate(ar, -inset, -inset);
        DrawCover(shown, artR, 38 * S);
        using (var edge = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1 * S, Color = White(0.08f) })
            _c.DrawRoundRect(shown, artR, artR, edge);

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
        // Title/artist: the outgoing pair drifts up and fades, the new one rises in.
        float tt = EaseOut(TextT);
        float outA = 1 - Clamp01(tt * 2.2f), inA = Clamp01((tt - 0.2f) / 0.8f);
        if (outA > 0 && !string.IsNullOrEmpty(_prevMedia.Title))
            DrawTitleBlock(_prevMedia, x0, w, top - 10 * S * tt, outA);
        DrawTitleBlock(media, x0, w, top + 10 * S * (1 - tt), inA);

        // ---- scrubber: thin bar that thickens under the cursor, no knob ----
        double dur = media.DurationSec;
        double elapsed = ComputeElapsed(media);
        bool seeking = _state.MediaSeeking || DateTime.UtcNow.Ticks < _state.MediaSeekStickyTicks;
        float prog = dur > 0 ? Clamp01((float)(elapsed / dur)) : 0f;
        if (seeking)
        {
            prog = Clamp01((float)_state.MediaSeekFraction);
            if (dur > 0) elapsed = prog * dur;
        }

        float barY = top + 64 * S;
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

        // ---- transport: solid vector glyphs ----
        float cy = top + 106 * S;
        float cx = (x0 + x1) / 2f;
        float gap = 54 * S;
        TransportButton(cx - gap, cy, 17 * S, 22 * S, () => _act.MediaControl("previous"), (x, y, s) => DrawSkip(x, y, s, forward: false));
        TransportButton(cx + gap, cy, 17 * S, 22 * S, () => _act.MediaControl("next"), (x, y, s) => DrawSkip(x, y, s, forward: true));
        if (media.IsPlaying)
            TransportButton(cx, cy, 24 * S, 26 * S, () => _act.MediaControl("toggle"), DrawPause);
        else
            TransportButton(cx, cy, 24 * S, 26 * S, () => _act.MediaControl("toggle"), DrawPlay);

        DrawVolume(x0, x1, ar.Bottom - 8 * S);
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
        Icon("\uE995", rx, cy, 12 * S, Fg2);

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
    // Timer
    // =====================================================================

    private float TimerProgress() =>
        _state.TimerTotal > 0 ? Clamp01((float)_state.TimerRemaining / _state.TimerTotal) : 0f;

    private void DrawTimer(SKRect b)
    {
        var tc = (SKColor)(uint)_state.TimerAccentArgb;
        float ringR = 54 * S, stroke = 7 * S;
        float cx = b.Left + 22 * S + ringR, cy = b.MidY + 2 * S;
        var oval = new SKRect(cx - ringR, cy - ringR, cx + ringR, cy + ringR);

        using (var track = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = stroke, Color = tc.WithAlpha(40) })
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
        Text(time, cx, cy + 6 * S, _displayBold, 25 * S, Fg, SKTextAlign.Center);
        Text(Loc.T("preset." + _state.TimerLabel), cx, cy + 24 * S, _textSemi, 11 * S, tc, SKTextAlign.Center);

        // ---- right column: presets + actions ----
        float x0 = oval.Right + 26 * S, x1 = b.Right - 22 * S;
        var presets = PomodoroTimer.Presets;
        float segH = 30 * S;
        var seg = new SKRect(x0, cy - 46 * S, x1, cy - 46 * S + segH);
        int sel = Array.FindIndex(presets, pr => pr.Label == _state.TimerLabel);
        Segmented(seg, presets.Select(pr => Loc.T("preset." + pr.Label)).ToArray(), Math.Max(0, sel),
            i => _act.TimerSelectPreset(i), "timer.seg", presets[Math.Max(0, sel)].Accent);

        float btnH = 40 * S;
        float by = cy + 4 * S;
        var reset = new SKRect(x1 - btnH, by, x1, by + btnH);
        var start = new SKRect(x0, by, reset.Left - 10 * S, by + btnH);
        RoundRect(start, btnH / 2, tc);
        string label = _state.TimerRunning ? Loc.T("timer.pause") : Loc.T("timer.start");
        string glyph = _state.TimerRunning ? "\uE769" : "\uE768";
        float lw = Measure(label, _textSemi, 13.5f * S) + 20 * S;
        float lx = start.MidX - lw / 2;
        var on = OnColor(tc);
        Icon(glyph, lx + 6 * S, start.MidY, 12 * S, on);
        Text(label, lx + 20 * S, Base(start.MidY, 13.5f), _textSemi, 13.5f * S, on);
        AddRegion(start, () => _act.TimerToggle(), dark: true);

        RoundRect(reset, btnH / 2, White(0.1f));
        Icon("\uE72C", reset.MidX, reset.MidY, 14 * S, Fg);
        AddRegion(reset, () => _act.TimerReset());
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
    // Tasks
    // =====================================================================

    private void DrawTasks(SKRect b)
    {
        if (_state.Composer.Active) { DrawComposer(b); return; }

        float padX = 20 * S;
        var tasks = _state.Settings.Tasks;
        int pending = tasks.Count(t => !t.Done);

        // Header
        float headY = b.Top + 30 * S;
        Text(Loc.T("tab.tasks"), b.Left + padX, headY, _display, 17 * S, Fg);
        if (tasks.Count > 0)
        {
            float tw = Measure(Loc.T("tab.tasks"), _display, 17 * S);
            Badge($"{pending}", b.Left + padX + tw + 8 * S, headY - 6 * S, Accent);
        }
        float addR = 14 * S;
        float addX = b.Right - padX - addR, addCy = headY - 6 * S;
        Circle(addX, addCy, addR, Accent);
        Icon("\uE710", addX, addCy, 12 * S, OnColor(Accent));
        AddRegion(new SKRect(addX - addR, addCy - addR, addX + addR, addCy + addR), () => _act.AddTask(), radius: addR, dark: true);

        var list = new SKRect(b.Left, headY + 14 * S, b.Right, b.Bottom);
        if (tasks.Count == 0)
        {
            Icon("\uE73E", b.MidX, list.Top + 44 * S, 24 * S, Fg3);
            Text(Loc.T("tasks.empty"), b.MidX, list.Top + 80 * S, _text, 12.5f * S, Fg2, SKTextAlign.Center);
            return;
        }

        float rowH = 42 * S;
        float scroll = BeginScroll(ViewKind.Tasks, list, tasks.Count * rowH + 8 * S);
        float y = list.Top - scroll;

        for (int i = 0; i < tasks.Count; i++, y += rowH)
        {
            if (y + rowH < list.Top || y > list.Bottom) continue;
            var item = tasks[i];
            var row = new SKRect(b.Left + 10 * S, y, b.Right - 10 * S, y + rowH);
            float midY = row.MidY;
            int idx = i;

            // Edit area (whole row) first so the check/remove buttons sit on top of it.
            AddRegion(new SKRect(row.Left + 40 * S, row.Top + 2 * S, row.Right - 36 * S, row.Bottom - 2 * S),
                () => _act.BeginEditTask(idx), radius: 12 * S);

            // Round checkbox.
            float cbX = row.Left + 20 * S, cbR = 9.5f * S;
            float done = Anim("task.done." + i, item.Done ? 1 : 0, 16);
            if (done > 0.01f) Circle(cbX, midY, cbR * (0.6f + 0.4f * done), Accent.WithAlpha((byte)(255 * done)));
            using (var ring = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1.6f * S, Color = Lerp(White(0.4f), Accent, done) })
                _c.DrawCircle(cbX, midY, cbR, ring);
            if (done > 0.5f) Icon("\uE73E", cbX, midY, 10 * S, OnColor(Accent));
            AddRegion(new SKRect(cbX - 16 * S, row.Top, cbX + 16 * S, row.Bottom), () => _act.ToggleTask(idx), radius: 14 * S);

            float tx = cbX + 20 * S;
            float removeX = row.Right - 16 * S;
            float textRight = removeX - 18 * S;

            if (item.DueAt is not null)
            {
                string label = FormatDue(item);
                bool overdue = item.IsOverdue;
                bool today = item.DueAt.Value.Date == DateTime.Today;
                var col = overdue ? Danger : item.Done ? Fg3 : today ? Accent : Fg2;
                float dw = Measure(label, _textSemi, 10.5f * S) + 16 * S;
                var chip = new SKRect(textRight - dw, midY - 10 * S, textRight, midY + 10 * S);
                RoundRect(chip, chip.Height / 2, overdue ? Danger.WithAlpha(40) : White(0.07f));
                Text(label, chip.MidX, Base(midY, 10.5f), _textSemi, 10.5f * S, col, SKTextAlign.Center);
                textRight = chip.Left - 8 * S;
            }

            string txt = Truncate(item.Text, _text, 13.5f * S, Math.Max(20 * S, textRight - tx));
            Text(txt, tx, Base(midY, 13.5f), _text, 13.5f * S, item.Done ? Fg3 : Fg);
            if (item.Done)
            {
                float w = Measure(txt, _text, 13.5f * S);
                using var strike = new SKPaint { IsAntialias = true, Color = Fg3, StrokeWidth = 1.2f * S };
                _c.DrawLine(tx, midY, tx + w, midY, strike);
            }

            // Remove "x": revealed on row hover.
            float show = Anim("task.x." + i, Hot(row) ? 1 : 0, 14);
            if (show > 0.01f) Icon("\uE711", removeX, midY, 10.5f * S, White(0.6f * show));
            AddRegion(new SKRect(removeX - 13 * S, midY - 13 * S, removeX + 13 * S, midY + 13 * S),
                () => _act.RemoveTask(idx), radius: 13 * S);

            if (i < tasks.Count - 1)
                Hline(tx, row.Right - 10 * S, row.Bottom);
        }

        EndScroll(ViewKind.Tasks, list);
    }

    private void DrawComposer(SKRect b)
    {
        var comp = _state.Composer;
        float padX = 20 * S;
        float left = b.Left + padX, right = b.Right - padX;

        float y = b.Top + 18 * S;
        Text(Loc.T(comp.EditIndex >= 0 ? "tab.tasks" : "tasks.new"), left, y + 12 * S, _display, 16 * S, Fg);
        y += 26 * S;

        // ---- text field ----
        float fieldH = 40 * S;
        var field = new SKRect(left, y, right, y + fieldH);
        RoundRect(field, 12 * S, White(0.08f));
        using (var border = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1.5f * S, Color = Accent })
            _c.DrawRoundRect(field, 12 * S, 12 * S, border);

        float tsize = 14 * S;
        float tbase = Base(field.MidY, 14);
        float textX = field.Left + 14 * S;
        string content = comp.Text;
        if (content.Length == 0) Text(Loc.T("tasks.placeholder"), textX, tbase, _text, tsize, Fg3);
        else Text(content, textX, tbase, _text, tsize, Fg);

        if (((int)(_time * 2) & 1) == 0)
        {
            int caret = Math.Clamp(comp.Caret, 0, content.Length);
            float cx = textX + Measure(content[..caret], _text, tsize);
            using var cp = new SKPaint { IsAntialias = true, Color = Accent, StrokeWidth = 1.6f * S };
            _c.DrawLine(cx, field.MidY - 10 * S, cx, field.MidY + 10 * S, cp);
        }
        _animating = true; // caret blink
        y += fieldH + 14 * S;

        // ---- date row ----
        float h = 30 * S;
        float labelW = 52 * S;
        Text(Loc.T("tasks.date"), left, Base(y + h / 2, 12), _textSemi, 12 * S, Fg2);
        float rx = left + labelW;
        if (!comp.HasDate)
        {
            rx += Chip(rx, y, h, Loc.T("tasks.today"), false, () => _act.ComposerQuickDate(0)) + 8 * S;
            Chip(rx, y, h, Loc.T("tasks.tomorrow"), false, () => _act.ComposerQuickDate(1));
        }
        else
        {
            SquareBtn(new SKRect(rx, y, rx + h, y + h), "\uE76B", () => _act.ComposerAdjustDate(-1));
            var pill = new SKRect(rx + h + 6 * S, y, rx + h + 6 * S + 108 * S, y + h);
            RoundRect(pill, h / 2, Accent);
            Text(FormatDate(comp.Date), pill.MidX, Base(pill.MidY, 12.5f), _textSemi, 12.5f * S, OnColor(Accent), SKTextAlign.Center);
            float ax = pill.Right + 6 * S;
            SquareBtn(new SKRect(ax, y, ax + h, y + h), "\uE76C", () => _act.ComposerAdjustDate(1));
            SquareBtn(new SKRect(ax + h + 10 * S, y, ax + 2 * h + 10 * S, y + h), "\uE711", () => _act.ComposerClearDate());
        }
        y += h + 12 * S;

        // ---- time row ----
        Text(Loc.T("tasks.time"), left, Base(y + h / 2, 12), _textSemi, 12 * S, Fg2);
        float tx = left + labelW;
        if (!comp.HasDate)
        {
            Text("—", tx, Base(y + h / 2, 12.5f), _text, 12.5f * S, Fg3);
        }
        else if (!comp.HasTime)
        {
            Chip(tx, y, h, Loc.T("tasks.addtime"), false, () => _act.ComposerToggleTime());
        }
        else
        {
            // [-] HH [+] : [-] MM [+]  [x]
            float sh = h;
            SquareBtn(new SKRect(tx, y, tx + sh, y + sh), "\uE738", () => _act.ComposerAdjustHour(-1));
            string hh = $"{comp.Hour:00}";
            Text(hh, tx + sh + 22 * S, Base(y + h / 2, 17), _display, 17 * S, Fg, SKTextAlign.Center);
            float hx = tx + sh + 44 * S;
            SquareBtn(new SKRect(hx, y, hx + sh, y + sh), "\uE710", () => _act.ComposerAdjustHour(1));
            Text(":", hx + sh + 9 * S, Base(y + h / 2, 17), _display, 17 * S, Fg3, SKTextAlign.Center);
            float mx = hx + sh + 18 * S;
            SquareBtn(new SKRect(mx, y, mx + sh, y + sh), "\uE738", () => _act.ComposerAdjustMinute(-5));
            Text($"{comp.Minute:00}", mx + sh + 22 * S, Base(y + h / 2, 17), _display, 17 * S, Fg, SKTextAlign.Center);
            float mx2 = mx + sh + 44 * S;
            SquareBtn(new SKRect(mx2, y, mx2 + sh, y + sh), "\uE710", () => _act.ComposerAdjustMinute(5));
            SquareBtn(new SKRect(mx2 + sh + 10 * S, y, mx2 + 2 * sh + 10 * S, y + sh), "\uE711", () => _act.ComposerToggleTime());
        }

        // ---- actions ----
        float btnH = 38 * S;
        float by = b.Bottom - btnH - 8 * S;
        float gap = 10 * S;
        float bw = (right - left - gap) / 2f;
        var cancel = new SKRect(left, by, left + bw, by + btnH);
        RoundRect(cancel, btnH / 2, White(0.1f));
        Text(Loc.T("tasks.cancel"), cancel.MidX, Base(cancel.MidY, 13.5f), _textSemi, 13.5f * S, Fg, SKTextAlign.Center);
        AddRegion(cancel, () => _act.ComposerCancel());

        bool canSave = comp.Text.Trim().Length > 0;
        var save = new SKRect(left + bw + gap, by, right, by + btnH);
        RoundRect(save, btnH / 2, canSave ? Accent : Accent.WithAlpha(90));
        Text(Loc.T("tasks.save"), save.MidX, Base(save.MidY, 13.5f), _textSemi, 13.5f * S, OnColor(Accent), SKTextAlign.Center);
        if (canSave) AddRegion(save, () => _act.ComposerCommit(), dark: true);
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
    // System monitor
    // =====================================================================

    private static readonly SKColor RamColor = new(100, 210, 255);
    private static readonly SKColor NetColor = new(48, 209, 88);

    private void DrawMonitor(SKRect b)
    {
        var m = _state.Monitor;
        float pad = 14 * S, gap = 8 * S;
        float top = b.Top + 14 * S, bottom = b.Bottom - 4 * S;
        float cw = (b.Width - pad * 2 - gap * 2) / 3f;

        var c1 = new SKRect(b.Left + pad, top, b.Left + pad + cw, bottom);
        var c2 = new SKRect(c1.Right + gap, top, c1.Right + gap + cw, bottom);
        var c3 = new SKRect(c2.Right + gap, top, b.Right - pad, bottom);

        float cpu = Anim("mon.cpu", m.CpuPercent, 6);
        float ram = Anim("mon.ram", m.RamPercent, 6);

        MonitorCard(c1, Loc.T("monitor.cpu"), m.HasData ? $"{Math.Round(cpu)}%" : "—", null,
            m.CpuHistory, 100f, Accent, null, null);
        MonitorCard(c2, Loc.T("monitor.ram"), m.HasData ? $"{Math.Round(ram)}%" : "—",
            m.HasData ? $"{m.RamUsedGb:0.0} / {m.RamTotalGb:0} GB" : null,
            m.RamHistory, 100f, RamColor, null, null);

        float netMax = 64 * 1024; // keep idle noise from filling the chart
        foreach (var v in m.DownHistory) netMax = Math.Max(netMax, v);
        foreach (var v in m.UpHistory) netMax = Math.Max(netMax, v);
        MonitorCard(c3, Loc.T("monitor.net"),
            m.HasData ? "\u2193 " + MonitorService.FormatRate(m.NetDownBps) : "—",
            m.HasData ? "\u2191 " + MonitorService.FormatRate(m.NetUpBps) : null,
            m.DownHistory, netMax, NetColor, m.UpHistory, White(0.45f), smallValue: true);
    }

    private void MonitorCard(SKRect r, string label, string value, string? sub,
        float[] history, float max, SKColor color, float[]? history2, SKColor? color2, bool smallValue = false)
    {
        RoundRect(r, 16 * S, Surface);
        float x = r.Left + 12 * S;
        Text(label, x, r.Top + 22 * S, _textSemi, 11 * S, Fg2);
        float vs = smallValue ? 14 : 22;
        Text(Truncate(value, _display, vs * S, r.Width - 20 * S), x, r.Top + (smallValue ? 46 : 52) * S, _display, vs * S, Fg);
        if (sub != null)
            Text(Truncate(sub, _text, 10.5f * S, r.Width - 20 * S), x, r.Top + (smallValue ? 64 : 70) * S, _text, 10.5f * S, Fg3);

        var chart = new SKRect(r.Left + 1 * S, r.Top + 82 * S, r.Right - 1 * S, r.Bottom - 1 * S);
        _c.Save();
        _c.ClipRoundRect(new SKRoundRect(new SKRect(r.Left, r.Top, r.Right, r.Bottom), 16 * S, 16 * S), SKClipOperation.Intersect, true);
        if (history2 != null && color2 is { } c2) Sparkline(chart, history2, max, c2, fill: false);
        Sparkline(chart, history, max, color, fill: true);
        _c.Restore();
    }

    private void Sparkline(SKRect area, float[] data, float max, SKColor color, bool fill)
    {
        if (data.Length < 2 || max <= 0) return;
        using var path = new SKPath();
        float step = area.Width / (data.Length - 1);
        for (int i = 0; i < data.Length; i++)
        {
            float v = Clamp01(data[i] / max);
            float px = area.Left + i * step;
            float py = area.Bottom - 6 * S - v * (area.Height - 12 * S);
            if (i == 0) path.MoveTo(px, py); else path.LineTo(px, py);
        }

        if (fill)
        {
            using var area2 = new SKPath(path);
            area2.LineTo(area.Right, area.Bottom);
            area2.LineTo(area.Left, area.Bottom);
            area2.Close();
            using var fp = new SKPaint { IsAntialias = true };
            fp.Shader = SKShader.CreateLinearGradient(new SKPoint(0, area.Top), new SKPoint(0, area.Bottom),
                new[] { color.WithAlpha(90), color.WithAlpha(0) }, new[] { 0f, 1f }, SKShaderTileMode.Clamp);
            _c.DrawPath(area2, fp);
        }
        using var sp = new SKPaint
        {
            IsAntialias = true, IsStroke = true, StrokeWidth = 1.6f * S, Color = color,
            StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round,
        };
        _c.DrawPath(path, sp);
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
    // Settings
    // =====================================================================

    private const float RowH = 42;

    private void DrawSettings(SKRect b)
    {
        var st = _state.Settings;
        var list = new SKRect(b.Left, b.Top + 6 * S, b.Right, b.Bottom);
        float scroll = BeginScroll(ViewKind.Settings, list, _settingsContentH);
        float y = list.Top - scroll + 8 * S;
        float startY = y;
        float rowH = RowH * S;

        // ---- Appearance ----
        y = SectionHeader(Loc.T("section.appearance"), y, b);
        var card = Card(y, rowH * 5, b);
        SwatchRow(card, y);
        y += rowH; Hline(card.Left + 14 * S, card.Right, y);
        var styles = new[] { IslandStyle.Attached, IslandStyle.Floating };
        SegmentRow(card, y, Loc.T("settings.style"),
            new[] { Loc.T("style.Attached"), Loc.T("style.Floating") },
            Array.IndexOf(styles, st.Style), i => _act.SetStyle(styles[i]), "seg.style");
        y += rowH; Hline(card.Left + 14 * S, card.Right, y);
        SwitchRow(card, y, Loc.T("settings.artcolor"), st.UseArtColor, () => _act.SetUseArtColor(!st.UseArtColor), "sw.art");
        y += rowH; Hline(card.Left + 14 * S, card.Right, y);
        var langs = new[] { AppLanguage.Portuguese, AppLanguage.English };
        SegmentRow(card, y, Loc.T("settings.language"), new[] { "PT", "EN" },
            Array.IndexOf(langs, st.Language), i => _act.SetLanguage(langs[i]), "seg.lang");
        y += rowH; Hline(card.Left + 14 * S, card.Right, y);
        var sides = new[] { IslandSide.Left, IslandSide.Center, IslandSide.Right };
        SegmentRow(card, y, Loc.T("settings.position"),
            new[] { Loc.T("pos.Left"), Loc.T("pos.Center"), Loc.T("pos.Right") },
            Array.IndexOf(sides, st.Position), i => _act.SetPosition(sides[i]), "seg.pos");
        y += rowH;

        // ---- Behavior ----
        y = SectionHeader(Loc.T("section.behavior"), y + 14 * S, b);
        card = Card(y, rowH * 2, b);
        var modes = new[] { ExpandMode.Click, ExpandMode.Hover };
        SegmentRow(card, y, Loc.T("settings.expandmode"),
            new[] { Loc.T("expandmode.Click"), Loc.T("expandmode.Hover") },
            Array.IndexOf(modes, st.ExpandMode), i => _act.SetExpandMode(modes[i]), "seg.expand");
        y += rowH; Hline(card.Left + 14 * S, card.Right, y);
        SwitchRow(card, y, Loc.T("settings.startup"), st.StartWithWindows,
            () => _act.SetStartWithWindows(!st.StartWithWindows), "sw.startup");
        y += rowH;

        // ---- Tabs ----
        y = SectionHeader(Loc.T("section.tabs"), y + 14 * S, b);
        y = TabChips(y, b);

        // ---- Alerts ----
        y = SectionHeader(Loc.T("section.alerts"), y + 14 * S, b);
        var kinds = new[] { AlertKind.Volume, AlertKind.Brightness, AlertKind.Battery, AlertKind.Connection };
        string[] kindKeys = { "alert.volume", "alert.brightness", "alert.battery", "alert.connection" };
        string[] kindIcons = { "\uE767", "\uE706", "\uE83F", "\uE701" };
        card = Card(y, rowH * kinds.Length, b);
        for (int i = 0; i < kinds.Length; i++)
        {
            var k = kinds[i];
            SwitchRow(card, y, Loc.T(kindKeys[i]), IsAlertOn(k), () => _act.ToggleAlert(k), "sw.alert." + k, kindIcons[i]);
            y += rowH;
            if (i < kinds.Length - 1) Hline(card.Left + 44 * S, card.Right, y);
        }

        // ---- Calendar ----
        y = SectionHeader(Loc.T("section.calendar"), y + 14 * S, b);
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
            Icon("\uE787", card.Left + 24 * S, y + rowH / 2, 13 * S, Accent);
            Text(Loc.T("settings.cal.connected"), card.Left + 44 * S, Base(y + rowH / 2, 13), _text, 13 * S, Fg);
            Text(status, card.Right - 14 * S, Base(y + rowH / 2, 12), _text, 12 * S,
                cal.Status == CalendarStatus.Error ? Danger : Fg3, SKTextAlign.Right);
            y += rowH; Hline(card.Left + 14 * S, card.Right, y);
            SwitchRow(card, y, Loc.T("settings.cal.reminders"), st.CalendarReminders,
                () => _act.SetCalendarReminders(!st.CalendarReminders), "sw.calrem");
            y += rowH; Hline(card.Left + 14 * S, card.Right, y);
            ButtonRow(card, y, Loc.T("settings.cal.remove"), Danger, () => _act.DisconnectCalendar());
            y += rowH;
        }
        else
        {
            var lines = Wrap(Loc.T("settings.cal.help"), _text, 11.5f * S, b.Width - 64 * S);
            float helpH = (14 + lines.Count * 16) * S;
            card = Card(y, helpH + rowH, b);
            float ly = y + 22 * S;
            foreach (var line in lines) { Text(line, card.Left + 14 * S, ly, _text, 11.5f * S, Fg2); ly += 16 * S; }
            y += helpH; Hline(card.Left + 14 * S, card.Right, y);
            ButtonRow(card, y, Loc.T("settings.cal.paste"), Accent, () => _act.PasteCalendarUrl(), "\uE71B");
            y += rowH;
        }

        // ---- Clipboard ----
        y = SectionHeader(Loc.T("section.clipboard"), y + 14 * S, b);
        card = Card(y, rowH, b);
        SwitchRow(card, y, Loc.T("settings.clippersist"), st.ClipboardPersist,
            () => _act.SetClipboardPersist(!st.ClipboardPersist), "sw.clip");
        y += rowH;

        // ---- Test ----
        y += 14 * S;
        card = Card(y, rowH, b);
        ButtonRow(card, y, Loc.T("settings.testnotif"), Accent, () => _act.TestNotification(), "\uE7ED");
        y += rowH + 12 * S;

        _settingsContentH = y - startY + 8 * S;
        EndScroll(ViewKind.Settings, list);
    }

    private float _settingsContentH = 900;

    private float SectionHeader(string title, float y, SKRect b)
    {
        Text(title.ToUpperInvariant(), b.Left + 30 * S, y + 14 * S, _textSemi, 10.5f * S, Fg3);
        return y + 22 * S;
    }

    private SKRect Card(float y, float h, SKRect b)
    {
        var r = new SKRect(b.Left + 16 * S, y, b.Right - 16 * S, y + h);
        RoundRect(r, 14 * S, Surface);
        return r;
    }

    private SKRect RowRect(SKRect card, float y) => new(card.Left, y, card.Right, y + RowH * S);

    private void SwitchRow(SKRect card, float y, string label, bool on, Action toggle, string key, string? icon = null)
    {
        var row = RowRect(card, y);
        float x = card.Left + 14 * S;
        if (icon != null)
        {
            Icon(icon, x + 10 * S, row.MidY, 13 * S, Fg2);
            x += 30 * S;
        }
        Text(label, x, Base(row.MidY, 13), _text, 13 * S, Fg);
        Switch(card.Right - 14 * S, row.MidY, on, key);
        AddRegion(SKRect.Inflate(row, -4 * S, -3 * S), toggle, radius: 10 * S);
    }

    private void SegmentRow(SKRect card, float y, string label, string[] options, int selected,
        Action<int> pick, string key)
    {
        var row = RowRect(card, y);
        Text(label, card.Left + 14 * S, Base(row.MidY, 13), _text, 13 * S, Fg);
        float segW = 0;
        foreach (var o in options) segW = Math.Max(segW, Measure(o, _textSemi, 11.5f * S));
        segW = (segW + 20 * S) * options.Length;
        var seg = new SKRect(card.Right - 10 * S - segW, row.MidY - 14 * S, card.Right - 10 * S, row.MidY + 14 * S);
        Segmented(seg, options, Math.Max(0, selected), pick, key, Accent);
    }

    private void ButtonRow(SKRect card, float y, string label, SKColor color, Action onClick, string? icon = null)
    {
        var row = RowRect(card, y);
        float lw = Measure(label, _textSemi, 13 * S);
        float iw = icon != null ? 20 * S : 0;
        float x = row.MidX - (lw + iw) / 2;
        if (icon != null) Icon(icon, x + 6 * S, row.MidY, 13 * S, color);
        Text(label, x + iw, Base(row.MidY, 13), _textSemi, 13 * S, color);
        AddRegion(SKRect.Inflate(row, -4 * S, -3 * S), onClick, radius: 10 * S);
    }

    private void SwatchRow(SKRect card, float y)
    {
        var row = RowRect(card, y);
        Text(Loc.T("settings.accent"), card.Left + 14 * S, Base(row.MidY, 13), _text, 13 * S, Fg);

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

    /// <summary>Wrapping multi-select chips (one per tab). Returns the bottom Y.</summary>
    private float TabChips(float y, SKRect b)
    {
        var tabs = AppSettings.ToggleableTabs;
        float left = b.Left + 16 * S, right = b.Right - 16 * S;
        float chipH = 30 * S, gap = 6 * S;

        // Measure rows first to size the card.
        var widths = tabs.Select(t => Measure(TabLabel(t), _textSemi, 12 * S) + 40 * S).ToArray();
        int rows = 1; float cx = left + 10 * S;
        foreach (var w in widths)
        {
            if (cx + w > right - 10 * S) { rows++; cx = left + 10 * S; }
            cx += w + gap;
        }
        float cardH = rows * chipH + (rows - 1) * gap + 20 * S;
        Card(y, cardH, b);

        float x = left + 10 * S, cy = y + 10 * S;
        for (int i = 0; i < tabs.Length; i++)
        {
            var t = tabs[i];
            if (x + widths[i] > right - 10 * S) { x = left + 10 * S; cy += chipH + gap; }
            var chip = new SKRect(x, cy, x + widths[i], cy + chipH);
            bool on = _state.Settings.EnabledTabs.Contains(t);
            float a = Anim("tabchip." + t, on ? 1 : 0, 16);
            RoundRect(chip, chipH / 2, Lerp(White(0.06f), Accent.WithAlpha(60), a));
            var col = Lerp(Fg2, Fg, a);
            Icon(TabIcon(t), chip.Left + 16 * S, chip.MidY, 12 * S, Lerp(Fg3, Accent, a));
            Text(TabLabel(t), chip.Left + 28 * S, Base(chip.MidY, 12), _textSemi, 12 * S, col);
            AddRegion(chip, () => _act.ToggleTab(t));
            x += widths[i] + gap;
        }
        return y + cardH;
    }

    private bool IsAlertOn(AlertKind kind) => kind switch
    {
        AlertKind.Volume => _state.Settings.AlertVolume,
        AlertKind.Brightness => _state.Settings.AlertBrightness,
        AlertKind.Battery => _state.Settings.AlertBattery,
        AlertKind.Connection => _state.Settings.AlertConnection,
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
        _animating = true;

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

    private void Segmented(SKRect r, string[] options, int selected, Action<int> pick, string key, SKColor color)
    {
        RoundRect(r, r.Height / 2, White(0.08f));
        float w = r.Width / options.Length;
        float pos = Anim(key, selected, 18);
        var ind = new SKRect(r.Left + pos * w + 2.5f * S, r.Top + 2.5f * S, r.Left + (pos + 1) * w - 2.5f * S, r.Bottom - 2.5f * S);
        RoundRect(ind, ind.Height / 2, color);
        var on = OnColor(color);
        for (int i = 0; i < options.Length; i++)
        {
            var seg = new SKRect(r.Left + i * w, r.Top, r.Left + (i + 1) * w, r.Bottom);
            float near = Clamp01(1 - Math.Abs(pos - i));
            Text(Truncate(options[i], _textSemi, 11.5f * S, w - 8 * S), seg.MidX, Base(seg.MidY, 11.5f),
                _textSemi, 11.5f * S, Lerp(Fg2, on, near), SKTextAlign.Center);
            int idx = i;
            AddRegion(seg, () => pick(idx), hover: i != selected);
        }
    }

    private void Switch(float right, float cy, bool on, string key)
    {
        float w = 42 * S, h = 25 * S;
        var r = new SKRect(right - w, cy - h / 2, right, cy + h / 2);
        float t = Anim(key, on ? 1 : 0, 16);
        RoundRect(r, h / 2, Lerp(White(0.16f), Accent, t));
        float kr = h / 2 - 2.5f * S;
        float kx = r.Left + h / 2 + t * (w - h);
        using (var sh = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 70), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 1.5f * S) })
            _c.DrawCircle(kx, cy + 1 * S, kr, sh);
        Circle(kx, cy, kr, SKColors.White);
    }

    private float Chip(float x, float y, float h, string label, bool active, Action onClick)
    {
        float w = Measure(label, _textSemi, 12 * S) + 24 * S;
        var r = new SKRect(x, y, x + w, y + h);
        RoundRect(r, h / 2, active ? Accent : White(0.1f));
        Text(label, r.MidX, Base(r.MidY, 12), _textSemi, 12 * S, active ? OnColor(Accent) : Fg, SKTextAlign.Center);
        AddRegion(r, onClick);
        return w;
    }

    private void SquareBtn(SKRect r, string glyph, Action onClick)
    {
        RoundRect(r, 9 * S, White(0.1f));
        Icon(glyph, r.MidX, r.MidY, 11 * S, Fg);
        AddRegion(r, onClick, radius: 9 * S);
    }

    private void IconButton(string glyph, float cx, float cy, float size, float hitR, Action onClick)
    {
        Icon(glyph, cx, cy, size, Fg);
        AddRegion(new SKRect(cx - hitR, cy - hitR, cx + hitR, cy + hitR), onClick, radius: hitR);
    }

    private void Badge(string text, float x, float cy, SKColor color)
    {
        float w = Math.Max(20 * S, Measure(text, _textSemi, 11 * S) + 12 * S);
        var r = new SKRect(x, cy - 10 * S, x + w, cy + 10 * S);
        RoundRect(r, r.Height / 2, color.WithAlpha(50));
        Text(text, r.MidX, Base(r.MidY, 11), _textSemi, 11 * S, color, SKTextAlign.Center);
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
    private float BeginScroll(ViewKind v, SKRect area, float contentH)
    {
        float max = Math.Max(0, contentH - area.Height);
        _maxScroll[(int)v] = max;
        float target = Math.Clamp(_state.Scroll[(int)v], 0, max);
        _state.Scroll[(int)v] = target;
        float shown = Anim("scroll." + v, target, 20);

        _c.Save();
        _c.ClipRect(area);
        _regionClip = area;
        return shown;
    }

    private void EndScroll(ViewKind v, SKRect area)
    {
        _regionClip = null;
        _c.Restore();

        float max = _maxScroll[(int)v];
        if (max <= 0.5f) return;
        float scroll = _anim.TryGetValue("scroll." + v, out var s) ? s : 0;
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
        _tp.Color = color;
        _tp.Typeface = tf;
        _tp.TextSize = size;
        _tp.TextAlign = align;
        _c.DrawText(s, x, y, _tp);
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
        var key = (s, tf, size);
        if (_measureCache.TryGetValue(key, out float w)) return w;
        _mp.Typeface = tf;
        _mp.TextSize = size;
        w = _mp.MeasureText(s);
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
            if (Measure(s[..mid] + ell, tf, size) <= maxWidth) lo = mid; else hi = mid - 1;
        }
        string result = lo == 0 ? ell : s[..lo].TrimEnd() + ell;
        if (_truncCache.Count > 1000) _truncCache.Clear();
        _truncCache[key] = result;
        return result;
    }

    private List<string> Wrap(string text, SKTypeface tf, float size, float maxW)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.Split(' '))
        {
            string t = line.Length == 0 ? word : line + " " + word;
            if (Measure(t, tf, size) <= maxW || line.Length == 0) line = t;
            else { lines.Add(line); line = word; }
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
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

    private static double ComputeElapsed(MediaSnapshot media)
    {
        double elapsed = media.PositionSec;
        if (media.IsPlaying && media.PosTicks > 0)
            elapsed += (DateTime.UtcNow.Ticks - media.PosTicks) / 1e7;
        if (media.DurationSec > 0) elapsed = Math.Min(elapsed, media.DurationSec);
        return elapsed < 0 ? 0 : elapsed;
    }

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
