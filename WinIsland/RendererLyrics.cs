using SkiaSharp;

namespace WinIsland;

/// <summary>
/// Apple-Music-style lyrics panel: a wide Music view with the artwork and
/// controls on the left and the synced lyrics on the right. The active line is
/// bright and sharp; the others are dimmed and blurred by distance; the list
/// glides to each new line with a slight per-line stagger (the "wave").
/// </summary>
public sealed partial class Renderer
{
    private const float LyrSize = 21f, LyrLineH = 26f, LyrGap = 14f, LyrDotsH = 30f;
    private const float LyrInactiveScale = 0.965f;
    private static readonly long BrowseTicks = TimeSpan.FromSeconds(3).Ticks;

    // Wrapped lines of the current lyrics, rebuilt when the lyrics or width change.
    private LyricsSnapshot? _lyrFor;
    private float _lyrForW, _lyrForS;
    private List<string>[] _lyrWrapped = Array.Empty<List<string>>();
    private readonly Dictionary<int, SKMaskFilter> _blurFilters = new();
    private float _lyrAppear = 1;

    private SKRect LyricsArtRect(SKRect b)
    {
        // The artwork spans the whole left column, so the column has no dead space.
        float pad = 20 * S, size = LyrColW * S;
        return new SKRect(b.Left + pad, b.Top + pad, b.Left + pad + size, b.Top + pad + size);
    }

    private const float LyrColW = 168f;

    /// <param name="appear">0..1 while opening: the lines rise in one after another.</param>
    private void DrawMusicLyrics(SKRect b, bool drawArt, float appear)
    {
        var media = _state.Media;
        bool has = media.HasSession && !string.IsNullOrEmpty(media.Title);
        _lyrAppear = appear;

        // ---- left column: artwork, title, scrubber, transport ----
        float colW = LyrColW * S;
        var ar = LyricsArtRect(b);
        if (drawArt) DrawMusicArt(ar, 12 * S, 38 * S, "lyrart");

        float x0 = ar.Left, x1 = ar.Left + colW;
        if (has)
        {
            float tt = EaseOut(TextT);
            float outA = 1 - Clamp01(tt * 2.2f), inA = Clamp01((tt - 0.2f) / 0.8f);
            float ty = ar.Bottom + 6 * S;
            if (outA > 0 && !string.IsNullOrEmpty(_prevMedia.Title))
                SmallTitleBlock(_prevMedia, x0, colW, ty - 8 * S * tt, outA);
            SmallTitleBlock(media, x0, colW, ty + 8 * S * (1 - tt), inA);

            DrawScrubber(x0, x1, ar.Bottom + 62 * S, media);
            DrawTransport((x0 + x1) / 2f, ar.Bottom + 100 * S, 48 * S, 0.9f, media);
        }

        // ---- right column: the lyrics ----
        var area = new SKRect(x1 + 26 * S, b.Top + 2 * S, b.Right - 22 * S, b.Bottom - 2 * S);
        DrawLyricsColumn(area, media, has);
    }

    private void SmallTitleBlock(MediaSnapshot m, float x0, float w, float top, float alpha)
    {
        if (alpha <= 0.01f) return;
        Text(Truncate(m.Title, _displayBold, 15 * S, w), x0, top + 18 * S, _displayBold, 15 * S, Fade(Fg, alpha));
        string artist = string.IsNullOrEmpty(m.Artist) ? "—" : m.Artist;
        Text(Truncate(artist, _text, 12.5f * S, w), x0, top + 36 * S, _text, 12.5f * S, Fade(Fg2, alpha));
    }

    /// <summary>Round toggle in the panel's top-right corner; filled white while the lyrics are open.</summary>
    private void LyricsButton(SKRect b)
    {
        float r = 14 * S;
        float cx = b.Right - 14 * S - r, cy = b.Top + 14 * S + r;
        var rect = new SKRect(cx - r, cy - r, cx + r, cy + r);
        float on = Anim("lyrbtn.on", _state.LyricsOpen ? 1 : 0, 14);
        float hv = Anim("lyrbtn.hot", Hot(rect) ? 1 : 0, 18);
        bool pressed = Hot(rect) && _state.PointerDown;
        float k = Anim("lyrbtn.press", pressed ? 0.88f : 1f, 24);
        Circle(cx, cy, r * k, Lerp(White(0.10f + 0.08f * hv), White(0.92f), on));
        DrawLyricsGlyph(cx, cy, 13 * S * k, Lerp(Fg, new SKColor(28, 28, 32), on));
        AddRegion(rect, () => _act.ToggleLyrics(), radius: r, hover: false);
    }

    /// <summary>Speech bubble with a quotation mark (the Apple Music lyrics symbol).</summary>
    private void DrawLyricsGlyph(float cx, float cy, float s, SKColor col)
    {
        using var p = new SKPaint
        {
            IsAntialias = true, Color = col, IsStroke = true, StrokeWidth = 1.5f * S,
            StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round,
        };
        float w = s, h = s * 0.78f;
        var r = new SKRect(cx - w / 2, cy - h / 2 - 1.2f * S, cx + w / 2, cy + h / 2 - 1.2f * S);
        using (var path = new SKPath())
        {
            path.AddRoundRect(r, h * 0.34f, h * 0.34f);
            path.MoveTo(r.Left + w * 0.24f, r.Bottom);
            path.LineTo(r.Left + w * 0.16f, r.Bottom + h * 0.32f);
            path.LineTo(r.Left + w * 0.44f, r.Bottom);
            _c.DrawPath(path, p);
        }
        // Two quote marks: a dot with a short curled tail each.
        p.StrokeWidth = 1.1f * S;
        float qr = s * 0.085f, qy = r.MidY - qr * 0.4f;
        for (int i = 0; i < 2; i++)
        {
            float qx = cx + (i == 0 ? -1 : 1) * s * 0.15f;
            p.IsStroke = false;
            _c.DrawCircle(qx, qy, qr, p);
            p.IsStroke = true;
            using var tail = new SKPath();
            tail.MoveTo(qx + qr * 0.9f, qy);
            tail.QuadTo(qx + qr * 1.1f, qy + qr * 2.0f, qx - qr * 0.5f, qy + qr * 2.6f);
            _c.DrawPath(tail, p);
        }
    }

    private void DrawLyricsColumn(SKRect area, MediaSnapshot media, bool has)
    {
        var lyr = _state.Lyrics;
        if (!has)
        {
            LyricsMessage(area, "\uE8D6", Loc.T("music.nothing"), null);
            return;
        }
        if (lyr.Key != media.ArtKey || lyr.Status is LyricsStatus.Loading or LyricsStatus.None)
        {
            LyricsLoading(area);
            return;
        }
        switch (lyr.Status)
        {
            case LyricsStatus.NotFound:
                LyricsMessage(area, "\uE8BD", Loc.T("lyrics.none"), Loc.T("lyrics.none.sub"));
                break;
            case LyricsStatus.Plain:
                PlainLyrics(area, lyr);
                break;
            default:
                SyncedLyrics(area, lyr, media);
                break;
        }
    }

    private void LyricsMessage(SKRect area, string icon, string title, string? sub)
    {
        float cy = area.MidY - (sub != null ? 18 * S : 6 * S);
        Icon(icon, area.MidX, cy - 22 * S, 24 * S, Fg3);
        Text(title, area.MidX, cy + 14 * S, _display, 15 * S, Fg2, SKTextAlign.Center);
        if (sub == null) return;
        var lines = Wrap(sub, _text, 12 * S, area.Width - 20 * S);
        for (int i = 0; i < Math.Min(2, lines.Count); i++)
            Text(lines[i], area.MidX, cy + 34 * S + i * 16 * S, _text, 12 * S, Fg3, SKTextAlign.Center);
    }

    /// <summary>Pulsing placeholder bars while the lyrics are being fetched.</summary>
    private void LyricsLoading(SKRect area)
    {
        float[] widths = { 0.86f, 0.62f, 0.76f, 0.48f };
        float y = area.Top + area.Height * 0.26f;
        for (int k = 0; k < widths.Length; k++)
        {
            float pulse = 0.5f + 0.5f * MathF.Sin((float)_time * 3.2f - k * 0.7f);
            var r = new SKRect(area.Left, y, area.Left + area.Width * widths[k], y + 17 * S);
            RoundRect(r, 8.5f * S, White(0.05f + 0.06f * pulse));
            y += 36 * S;
        }
        RequestWake(1 / 30f);
    }

    private void EnsureLyricsLayout(LyricsSnapshot lyr, float width)
    {
        if (ReferenceEquals(lyr, _lyrFor) && Math.Abs(width - _lyrForW) < 0.5f && _lyrForS == S) return;
        bool newLyrics = !ReferenceEquals(lyr, _lyrFor);
        _lyrFor = lyr;
        _lyrForW = width;
        _lyrForS = S;
        var lines = lyr.Lines;
        _lyrWrapped = new List<string>[lines.Length];
        for (int i = 0; i < lines.Length; i++)
            _lyrWrapped[i] = lines[i].Text.Length == 0 ? new List<string>() : Wrap(lines[i].Text, _displayBold, LyrSize * S, width);

        // A new song's lines start at rest instead of easing over from the old song.
        if (newLyrics)
            foreach (var key in _anim.Keys.Where(k => k.StartsWith("lyr.", StringComparison.Ordinal)).ToList())
                _anim.Remove(key);
    }

    private void SyncedLyrics(SKRect area, LyricsSnapshot lyr, MediaSnapshot media)
    {
        var lines = lyr.Lines;
        int n = lines.Length;
        EnsureLyricsLayout(lyr, area.Width);
        float size = LyrSize * S, lineH = LyrLineH * S, gap = LyrGap * S;

        double dur = media.DurationSec;
        double t = ComputeElapsed(media);
        if ((_state.MediaSeeking || DateTime.UtcNow.Ticks < _state.MediaSeekStickyTicks) && dur > 0)
            t = _state.MediaSeekFraction * dur;
        int active = lyr.IndexAt(t);

        // Line heights (instrumental breaks open up only while they are current)
        // and their stacked positions.
        var heights = new float[n];
        var ys = new float[n + 1];
        float y = 0;
        for (int i = 0; i < n; i++)
        {
            float h;
            if (lines[i].Text.Length == 0)
                h = Anim($"lyr.g{i}", i == active ? LyrDotsH * S : 0, 10);
            else
                h = _lyrWrapped[i].Count * lineH;
            heights[i] = h;
            ys[i] = y;
            float g = lines[i].Text.Length == 0 ? gap * (h / (LyrDotsH * S)) : gap;
            y += h + g;
        }
        ys[n] = y;

        float anchor = area.Top + area.Height * 0.30f;
        float target = active >= 0 ? ys[active] : 0;

        // Wheel browsing: a manual offset that eases back after a few seconds.
        long now = DateTime.UtcNow.Ticks;
        bool browsing = now - _state.LyricsScrollTicks < BrowseTicks;
        if (!browsing) _state.LyricsScroll = 0;
        _state.LyricsScroll = Math.Clamp(_state.LyricsScroll, -target, Math.Max(0, ys[n] - target - lineH));
        if (browsing) RequestWake((float)((_state.LyricsScrollTicks + BrowseTicks - now) / 1e7) + 0.02f);
        float manual = Anim("lyr.manual", _state.LyricsScroll, 14);
        float browse = Anim("lyr.browse", browsing ? 1 : 0, 6);

        // Wake for the next line change while playing.
        if (media.IsPlaying && active + 1 < n)
            RequestWake((float)(lines[active + 1].Time - LyricsSnapshot.Lead - t) + 0.01f);

        _c.Save();
        _c.ClipRect(area);
        _c.SaveLayer(SKRect.Inflate(area, 2 * S, 2 * S), null);
        var prevClip = _regionClip;
        _regionClip = area;

        for (int i = 0; i < n; i++)
        {
            // Lines below the active one follow a little later: the "wave".
            int after = active < 0 ? i + 1 : i - active;
            float speed = after <= 0 ? 9f : 9f - 1.1f * Math.Min(after, 5);
            float off = Anim($"lyr.o{i}", target, speed);
            float top = anchor + ys[i] - off - manual;
            float h = heights[i];
            if (top > area.Bottom + 30 * S || top + Math.Max(h, lineH) < area.Top - 30 * S) continue;

            if (lines[i].Text.Length == 0)
            {
                if (h > 0.5f)
                {
                    double t1 = i + 1 < n ? lines[i + 1].Time - LyricsSnapshot.Lead : lines[i].Time + 4;
                    LyricDots(area.Left, top, h, t, lines[i].Time - LyricsSnapshot.Lead, t1, media.IsPlaying);
                }
                continue;
            }

            bool isActive = i == active;
            int dist = active < 0 ? i + 1 : Math.Abs(i - active);
            // Opening: lines rise in one after another, the sung one first.
            float rise = _lyrAppear >= 1 ? 1 : Clamp01((_lyrAppear - Math.Min(dist, 6) * 0.07f) / 0.58f);
            rise = EaseOut(rise);
            top += (1 - rise) * 16 * S;
            var hit = new SKRect(area.Left - 8 * S, top - 5 * S, area.Right, top + h + 3 * S);
            bool hot = dur > 0 && Hot(hit);
            float a = Anim($"lyr.a{i}", isActive ? 1f : hot ? 0.62f : 0.34f + 0.12f * browse, 10);
            float blur = Anim($"lyr.b{i}", isActive || hot ? 0 : Math.Min(dist, 4) * 0.8f * S * (1 - browse), 8);
            float sc = Anim($"lyr.s{i}", isActive ? 1f : LyrInactiveScale, 9);

            if (dur > 0)
            {
                double seekTo = lines[i].Time;
                AddRegion(hit, () =>
                {
                    _state.LyricsScroll = 0;
                    _state.LyricsScrollTicks = 0;
                    _act.MediaSeek((float)Math.Clamp(seekTo / dur, 0, 1));
                }, radius: 10 * S);
            }

            _c.Save();
            _c.Scale(sc, sc, area.Left, top + h / 2);
            var col = White(a * rise);
            var wrapped = _lyrWrapped[i];
            for (int j = 0; j < wrapped.Count; j++)
                BlurText(wrapped[j], area.Left, top + (j + 1) * lineH - 6 * S, _displayBold, size, col, blur);
            _c.Restore();
        }
        _regionClip = prevClip;

        FadeEdges(area, 0.16f, 0.80f);
        _c.Restore(); // layer
        _c.Restore(); // clip
    }

    /// <summary>
    /// Instrumental break: three dots that light up one by one across the gap,
    /// breathing gently, then shrink away right before the next line.
    /// </summary>
    private void LyricDots(float x, float top, float h, double t, double t0, double t1, bool playing)
    {
        float open = Clamp01(h / (LyrDotsH * S));
        float p = t1 > t0 ? Clamp01((float)((t - t0) / (t1 - t0))) : 0;
        float end = p > 0.9f ? 1 - (p - 0.9f) / 0.1f : 1;
        float breathe = 1 + 0.08f * MathF.Sin((float)_time * 2.6f);
        float sc = open * (0.55f + 0.45f * end) * breathe;
        float r = 4.4f * S * sc, spacing = 14 * S * sc;
        float cy = top + h / 2;
        for (int k = 0; k < 3; k++)
        {
            float fill = Clamp01(p * 3 - k);
            Circle(x + r + k * spacing, cy, r, White((0.28f + 0.72f * fill) * open * end));
        }
        if (playing) RequestWake(1 / 30f);
    }

    /// <summary>Unsynced lyrics: a calm, wheel-scrollable column of text.</summary>
    private void PlainLyrics(SKRect area, LyricsSnapshot lyr)
    {
        Text(Loc.T("lyrics.unsynced").ToUpperInvariant(), area.Left, area.Top + 22 * S, _textSemi, 10 * S, Fg3);
        var list = new SKRect(area.Left, area.Top + 32 * S, area.Right, area.Bottom);
        float size = 15 * S, lineH = 21 * S;

        var rows = new List<string?>();
        foreach (var l in lyr.PlainLines)
        {
            if (l.Length == 0) { rows.Add(null); continue; }
            rows.AddRange(Wrap(l, _textSemi, size, list.Width));
        }
        float content = rows.Sum(r => r == null ? 10 * S : lineH) + 30 * S;
        float max = Math.Max(0, content - list.Height);
        _state.LyricsScroll = Math.Clamp(_state.LyricsScroll, 0, max);
        float off = Anim("lyr.plain", _state.LyricsScroll, 16);

        _c.Save();
        _c.ClipRect(list);
        _c.SaveLayer(SKRect.Inflate(list, 2 * S, 2 * S), null);
        float y = list.Top + 6 * S - off;
        foreach (var r in rows)
        {
            if (r == null) { y += 10 * S; continue; }
            y += lineH;
            if (y < list.Top - lineH || y > list.Bottom + lineH) continue;
            Text(r, list.Left, y - 5 * S, _textSemi, size, White(0.82f));
        }
        FadeEdges(list, off > 1 ? 0.08f : 0f, 0.86f);
        _c.Restore();
        _c.Restore();
    }

    /// <summary>Fades the current layer's top and bottom edges to transparent (call inside a SaveLayer).</summary>
    private void FadeEdges(SKRect area, float topStop, float bottomStop)
    {
        using var mask = new SKPaint { BlendMode = SKBlendMode.DstIn };
        mask.Shader = SKShader.CreateLinearGradient(new SKPoint(0, area.Top), new SKPoint(0, area.Bottom),
            new[] { topStop > 0 ? SKColors.Transparent : SKColors.Black, SKColors.Black, SKColors.Black, SKColors.Transparent },
            new[] { 0f, Math.Max(topStop, 0.001f), bottomStop, 1f }, SKShaderTileMode.Clamp);
        _c.DrawRect(SKRect.Inflate(area, 2 * S, 2 * S), mask);
    }

    /// <summary>Text with an optional gaussian blur (cached mask filters by quantized sigma).</summary>
    private void BlurText(string s, float x, float y, SKTypeface tf, float size, SKColor color, float sigma)
    {
        int q = (int)MathF.Round(sigma * 4);
        if (q <= 0) { Text(s, x, y, tf, size, color); return; }
        if (!_blurFilters.TryGetValue(q, out var mf))
        {
            mf = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, q / 4f);
            _blurFilters[q] = mf;
        }
        _tp.MaskFilter = mf;
        Text(s, x, y, tf, size, color);
        _tp.MaskFilter = null;
    }
}
