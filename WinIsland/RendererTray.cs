using SkiaSharp;

namespace WinIsland;

/// <summary>
/// File tray tab: a grid of files dropped on the island. Click opens a file,
/// dragging a tile carries it out (copy), the × removes it, the phone button
/// sends it with LocalSend. While files are dragged over the island the view
/// turns into drop targets: the tray, and each phone found on the network.
/// </summary>
public sealed partial class Renderer
{
    private const int TrayCols = 4;
    private const float TrayTileH = 104f;

    private void DrawTray(SKRect b)
    {
        float padX = 20 * S;
        var tray = _state.Tray;
        var items = tray?.Items ?? (IReadOnlyList<TrayItem>)Array.Empty<TrayItem>();
        var phones = _state.AllPhones;
        bool sending = _state.Transfers.Any(t => t.Upload);

        // ---- header ----
        float headY = b.Top + 30 * S;
        Text(Loc.T("tab.tray"), b.Left + padX, headY, _display, 17 * S, Fg);
        if (items.Count > 0)
        {
            float tw = Measure(Loc.T("tab.tray"), _display, 17 * S);
            string count = items.Count == 1 ? Loc.T("tray.count1") : string.Format(Loc.T("tray.count"), items.Count);
            count += " · " + Loc.T("tray.hint");
            Text(count, b.Left + padX + tw + 10 * S, headY, _text, 11 * S, Fg3);
        }
        if (sending || items.Count > 0)
        {
            string label = sending ? Loc.T("ls.cancel") : Loc.T("tray.clear");
            float cw = Measure(label, _textSemi, 12 * S) + 22 * S;
            var btn = new SKRect(b.Right - padX - cw, headY - 18 * S, b.Right - padX, headY + 6 * S);
            RoundRect(btn, btn.Height / 2, sending ? Danger.WithAlpha(46) : White(0.08f));
            Text(label, btn.MidX, Base(btn.MidY, 12), _textSemi, 12 * S, sending ? Danger : Fg, SKTextAlign.Center);
            AddRegion(btn, sending ? () => _act.CancelTransfer() : () => _act.ClearTray());
        }

        var list = new SKRect(b.Left, headY + 12 * S, b.Right, b.Bottom);

        // ---- "send to which device?" bar ----
        if (_state.SendPick is { } pick && !_state.DropHover)
        {
            var bar = new SKRect(list.Left + padX, list.Top + 2 * S, list.Right - padX, list.Top + 40 * S);
            SendPickBar(bar, pick.Count, phones);
            list = new SKRect(list.Left, bar.Bottom + 6 * S, list.Right, list.Bottom);
        }

        float drop = Anim("tray.drop", _state.DropHover ? 1 : 0, 12);
        var zoneArea = new SKRect(list.Left + padX, list.Top + 4 * S, list.Right - padX, list.Bottom - 14 * S);
        _state.DropTargets.Clear();

        if (items.Count == 0)
        {
            if (drop > 0.01f) DropTargets(zoneArea, drop, phones);
            else DropZone(zoneArea, 0, false, "\uE896", Loc.T("tray.empty"), IosTeal, empty: true);
            return;
        }

        // ---- grid ----
        float tileW = (list.Width - padX * 2 + 8 * S) / TrayCols;
        float tileH = TrayTileH * S;
        int rows = (items.Count + TrayCols - 1) / TrayCols;
        float scroll = BeginScroll(ViewKind.Tray, list, rows * tileH + 24 * S);
        float dim = 1 - 0.7f * drop;
        if (dim < 0.999f) BeginLayer(dim, drop * 3 * S, list);

        for (int i = 0; i < items.Count; i++)
        {
            int row = i / TrayCols, col = i % TrayCols;
            float x = list.Left + padX - 4 * S + col * tileW;
            float y = list.Top + 4 * S + row * tileH - scroll;
            if (y + tileH < list.Top || y > list.Bottom) continue;
            TrayTile(items[i], new SKRect(x, y, x + tileW, y + tileH - 6 * S), i);
        }

        if (dim < 0.999f) _c.Restore();
        EndScroll(ViewKind.Tray, list);

        if (drop > 0.01f) DropTargets(zoneArea, drop, phones);
    }

    /// <summary>
    /// Drop targets while files hover: the tray on the left, one target per
    /// LocalSend device on the right (or a hint to open LocalSend).
    /// </summary>
    private void DropTargets(SKRect area, float appear, LsDevice[] phones)
    {
        float gap = 10 * S;
        float split = area.Left + area.Width * (phones.Length > 0 ? 0.5f : 0.62f);
        var trayZone = new SKRect(area.Left, area.Top, split - gap / 2, area.Bottom);
        Target(trayZone, "tray", appear, "\uE7B8", Loc.T("tray.keep"), IosTeal);

        var right = new SKRect(split + gap / 2, area.Top, area.Right, area.Bottom);
        if (phones.Length == 0)
        {
            DropZone(right, appear * 0.45f, false, "\uE8EA", Loc.T("ls.nodevice"), IosGray, empty: false);
            return;
        }
        int n = Math.Min(phones.Length, 3);
        float h = (right.Height - gap * (n - 1)) / n;
        for (int i = 0; i < n; i++)
        {
            var z = new SKRect(right.Left, right.Top + i * (h + gap), right.Right, right.Top + i * (h + gap) + h);
            var p = phones[i];
            Target(z, p.Fingerprint, appear, p.IsMobile ? "\uE8EA" : "\uE7F8",
                string.Format(Loc.T("ls.sendto"), p.Alias) + (p.IsQuickShare ? " · Quick Share" : ""), p.IsQuickShare ? IosGreen : IosBlue);
        }
    }

    private void Target(SKRect r, string id, float appear, string icon, string text, SKColor accent)
    {
        var mapped = _c.TotalMatrix.MapRect(r);
        _state.DropTargets.Add((mapped, id));
        bool hover = _state.DropHover && mapped.Contains(_state.DropX, _state.DropY);
        float hv = Anim("dz.hv." + id, hover ? 1 : 0, 14);
        DropZone(r, appear * (0.55f + 0.45f * hv), hover, icon, text, accent, empty: false);
    }

    /// <summary>Dashed drop target; glows and breathes while it's the one under the cursor.</summary>
    private void DropZone(SKRect r, float active, bool hover, string icon, string text, SKColor accent, bool empty)
    {
        float pulse = hover ? 0.5f + 0.5f * MathF.Sin((float)_time * 4f) : 0;
        if (active > 0.01f) RequestWake(1 / 30f);
        float a = empty ? Math.Max(0.35f, active) : active;
        if (a < 0.01f) return;

        RoundRect(r, 16 * S, accent.WithAlpha((byte)(255 * (0.05f + 0.10f * active + 0.05f * pulse))));
        using (var p = new SKPaint
        {
            IsAntialias = true, IsStroke = true, StrokeWidth = 1.6f * S,
            Color = Lerp(White(0.22f), accent, active).WithAlpha((byte)(255 * Math.Max(a, 0.5f))),
            PathEffect = SKPathEffect.CreateDash(new[] { 7 * S, 6 * S }, (float)(_time * 18 % 13) * S * (hover ? 1 : 0)),
        })
            _c.DrawRoundRect(SKRect.Inflate(r, -1 * S, -1 * S), 15 * S, 15 * S, p);

        bool small = r.Height < 70 * S;
        float lift = -3 * S * (hover ? 1 : 0);
        var iconCol = Lerp(Fg3, accent, active);
        var tf = hover ? _textSemi : _text;
        if (small)
        {
            // Compact row: icon + label side by side.
            float iconX = r.Left + 22 * S;
            Icon(icon, iconX, r.MidY, 16 * S, iconCol);
            Text(Truncate(text, tf, 12 * S, r.Right - iconX - 22 * S), iconX + 16 * S, Base(r.MidY, 12), tf, 12 * S, Lerp(Fg2, Fg, active));
            return;
        }
        Icon(icon, r.MidX, r.MidY - 14 * S + lift, (22 + 3 * active) * S, iconCol);
        foreach (var (line, i) in Wrap(text, tf, 12.5f * S, r.Width - 24 * S).Take(2).Select((l, i) => (l, i)))
            Text(line, r.MidX, r.MidY + 20 * S + lift + i * 16 * S, tf, 12.5f * S, Lerp(Fg2, Fg, active), SKTextAlign.Center);
    }

    private void SendPickBar(SKRect bar, int count, LsDevice[] phones)
    {
        RoundRect(bar, bar.Height / 2, White(0.06f));
        string label = Loc.T("ls.pick");
        float x = bar.Left + 14 * S;
        Text(label, x, Base(bar.MidY, 12), _textSemi, 12 * S, Fg2);
        x += Measure(label, _textSemi, 12 * S) + 10 * S;

        string cancel = Loc.T("ls.cancel");
        float cancelW = Measure(cancel, _textSemi, 12 * S) + 20 * S;
        var cancelR = new SKRect(bar.Right - 6 * S - cancelW, bar.Top + 6 * S, bar.Right - 6 * S, bar.Bottom - 6 * S);
        Text(cancel, cancelR.MidX, Base(cancelR.MidY, 12), _textSemi, 12 * S, Fg2, SKTextAlign.Center);
        AddRegion(cancelR, () => _act.CancelSendPick(), radius: cancelR.Height / 2);

        if (phones.Length == 0)
        {
            Text(Truncate(Loc.T("ls.searching"), _text, 12 * S, cancelR.Left - x - 8 * S), x, Base(bar.MidY, 12), _text, 12 * S, Fg3);
            return;
        }
        foreach (var p in phones.Take(3))
        {
            string name = Truncate(p.Alias, _textSemi, 12 * S, 110 * S);
            float w = Measure(name, _textSemi, 12 * S) + 40 * S;
            if (x + w > cancelR.Left - 6 * S) break;
            var chip = new SKRect(x, bar.Top + 6 * S, x + w, bar.Bottom - 6 * S);
            var chipCol = p.IsQuickShare ? IosGreen : IosBlue;
            RoundRect(chip, chip.Height / 2, chipCol.WithAlpha(56));
            Icon(p.IsMobile ? "\uE8EA" : "\uE7F8", chip.Left + 14 * S, chip.MidY, 11 * S, chipCol);
            Text(name, chip.Left + 26 * S, Base(chip.MidY, 12), _textSemi, 12 * S, Fg);
            string fp = p.Fingerprint;
            AddRegion(chip, () => _act.SendPickTo(fp), radius: chip.Height / 2);
            x += w + 6 * S;
        }
    }

    private void TrayTile(TrayItem item, SKRect r, int index)
    {
        bool hot = Hot(r);
        float hv = Anim("tray.hv." + index, hot ? 1 : 0, 16);
        if (hv > 0.01f) RoundRect(r, 12 * S, White(0.06f * hv));

        // Badges first so they win the hit test over the tile.
        float box = 58 * S;
        var thumb = new SKRect(r.MidX - box / 2, r.Top + 8 * S, r.MidX + box / 2, r.Top + 8 * S + box);
        var xr = new SKRect(thumb.Right - 8 * S, thumb.Top - 8 * S, thumb.Right + 10 * S, thumb.Top + 10 * S);
        var pr = new SKRect(thumb.Left - 10 * S, thumb.Top - 8 * S, thumb.Left + 8 * S, thumb.Top + 10 * S);
        if (hv > 0.01f)
        {
            AddRegion(xr, () => _act.RemoveTrayItem(item), radius: 9 * S, hover: false);
            if (!item.Missing) AddRegion(pr, () => _act.SendTrayItem(item), radius: 9 * S, hover: false);
        }

        AddDragOutRegion(r, () => _act.OpenTrayItem(item), () => _act.DragTrayItem(item));

        // Thumbnail (photo previews fill a rounded square; icons sit whole).
        var img = item.Thumb;
        float alpha = item.Missing ? 0.35f : 1f;
        if (img != null)
        {
            float sc = Math.Min(thumb.Width / img.Width, thumb.Height / img.Height);
            float w = img.Width * sc, h = img.Height * sc;
            var dst = new SKRect(thumb.MidX - w / 2, thumb.MidY - h / 2, thumb.MidX + w / 2, thumb.MidY + h / 2);
            using var p = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true, Color = SKColors.White.WithAlpha((byte)(255 * alpha)) };
            _c.Save();
            _c.ClipRoundRect(new SKRoundRect(dst, 7 * S, 7 * S), SKClipOperation.Intersect, true);
            _c.DrawImage(img, dst, p);
            _c.Restore();
        }
        else
        {
            RoundRect(thumb, 12 * S, White(0.07f));
            Icon(item.IsFolder ? "\uE8B7" : "\uE8A5", thumb.MidX, thumb.MidY, 22 * S, White(0.5f * alpha));
        }

        // Name: up to two centered lines.
        float nameW = r.Width - 10 * S;
        float ny = thumb.Bottom + 15 * S;
        var col = item.Missing ? Fg3 : Fg;
        if (item.Missing)
        {
            Text(Truncate(item.Name, _text, 11 * S, nameW), r.MidX, ny, _text, 11 * S, col, SKTextAlign.Center);
            Text(Loc.T("tray.missing"), r.MidX, ny + 14 * S, _text, 10 * S, Danger.WithAlpha(200), SKTextAlign.Center);
        }
        else
        {
            var lines = Wrap(item.Name, _text, 11 * S, nameW);
            for (int j = 0; j < Math.Min(2, lines.Count); j++)
            {
                string line = j == 1 && lines.Count > 2 ? Truncate(string.Join(" ", lines.Skip(1)), _text, 11 * S, nameW) : lines[j];
                if (j == 0 && lines.Count == 1) line = Truncate(line, _text, 11 * S, nameW);
                Text(line, r.MidX, ny + j * 14 * S, _text, 11 * S, col, SKTextAlign.Center);
            }
        }

        // Hover badges: × removes, the phone sends with LocalSend.
        if (hv > 0.01f)
        {
            byte a = (byte)(255 * hv);
            Circle(xr.MidX, xr.MidY, 9 * S, (Hot(xr) ? new SKColor(110, 110, 118) : new SKColor(70, 70, 76)).WithAlpha(a));
            Icon("\uE711", xr.MidX, xr.MidY, 8 * S, White(0.95f * hv));
            if (!item.Missing)
            {
                Circle(pr.MidX, pr.MidY, 9 * S, (Hot(pr) ? IosBlue : IosBlue.WithAlpha(200)).WithAlpha(a));
                Icon("\uE8EA", pr.MidX, pr.MidY, 9 * S, White(0.95f * hv));
            }
        }
    }

    /// <summary>
    /// A phone asking to send files, AirDrop-style: who (avatar + name), what
    /// (count, size and file chips), the PIN to compare with the phone, a
    /// countdown to the automatic decline, and Decline / Accept.
    /// </summary>
    private void DrawIncoming(SKRect b, IncomingRequest req)
    {
        float pad = 18 * S;
        bool qs = req.Via == "Quick Share";
        var tint = qs ? IosGreen : IosBlue;
        float appear = EaseOut(AnimFrom("inc.in", 1, 0, 7));
        if (appear < 1) _animating = true;

        // ---- sender ----
        float av = 46 * S;
        var ar = new SKRect(b.Left + pad, b.Top + pad, b.Left + pad + av, b.Top + pad + av);
        using (var p = new SKPaint { IsAntialias = true })
        {
            p.Shader = SKShader.CreateLinearGradient(new SKPoint(ar.Left, ar.Top), new SKPoint(ar.Right, ar.Bottom),
                new[] { Lerp(tint, SKColors.White, 0.25f), Lerp(tint, SKColors.Black, 0.25f) }, null, SKShaderTileMode.Clamp);
            _c.DrawCircle(ar.MidX, ar.MidY, av / 2, p);
        }
        string initial = req.From.Length > 0 ? char.ToUpperInvariant(req.From[0]).ToString() : "?";
        Text(initial, ar.MidX, Base(ar.MidY, 19), _displayBold, 19 * S, SKColors.White, SKTextAlign.Center);
        // Small phone badge on the avatar.
        Circle(ar.Right - 7 * S, ar.Bottom - 7 * S, 9 * S, new SKColor(28, 28, 30));
        Icon("\uE8EA", ar.Right - 7 * S, ar.Bottom - 7 * S, 9 * S, tint);

        float tx = ar.Right + 14 * S;
        float right = b.Right - pad;

        // PIN pill on the right (Quick Share shows the same code on the phone).
        float pinW = 0;
        if (req.Pin.Length > 0)
        {
            string digits = string.Join(" ", req.Pin.ToCharArray());
            float dw = Measure(digits, _displayBold, 14 * S), lw = Measure("PIN", _textSemi, 9.5f * S);
            pinW = dw + lw + 26 * S;
            var pill = new SKRect(right - pinW, ar.Top + 4 * S, right, ar.Top + 30 * S);
            RoundRect(pill, pill.Height / 2, tint.WithAlpha(40));
            Text("PIN", pill.Left + 11 * S, Base(pill.MidY, 9.5f), _textSemi, 9.5f * S, tint);
            Text(digits, pill.Right - 11 * S, Base(pill.MidY, 14), _displayBold, 14 * S, Fg, SKTextAlign.Right);
        }

        float tw = right - tx - (pinW > 0 ? pinW + 10 * S : 0);
        Text(Truncate(req.From, _textSemi, 15 * S, tw), tx, ar.Top + 19 * S, _textSemi, 15 * S, Fg);
        string what = req.FileCount <= 1 ? Loc.T("ls.wants1") : string.Format(Loc.T("ls.wantsn"), req.FileCount);
        what += " · " + FormatBytes(req.TotalBytes);
        Text(Truncate(what, _text, 12 * S, tw), tx, ar.Top + 37 * S, _text, 12 * S, Fg2);
        Text(req.Via, tx, ar.Top + 53 * S, _textSemi, 10.5f * S, tint.WithAlpha(220));

        // ---- file chips ----
        var names = req.Names.Count > 0 ? req.Names : new List<string> { req.FirstName };
        float cy = ar.Bottom + 34 * S, ch = 26 * S;
        float x = b.Left + pad;
        int extra = req.FileCount - names.Count;
        float extraW = extra > 0 ? Measure("+" + extra, _textSemi, 11 * S) + 20 * S : 0;
        float maxChip = (right - x - extraW - 6 * S * names.Count) / Math.Max(1, names.Count);
        for (int i = 0; i < names.Count; i++)
        {
            float a = Clamp01((appear - 0.15f * i) / 0.7f);
            string label = Truncate(names[i], _text, 11 * S, Math.Min(maxChip, 150 * S) - 30 * S);
            float w = Measure(label, _text, 11 * S) + 32 * S;
            var chip = new SKRect(x, cy - ch / 2 + (1 - a) * 6 * S, x + w, cy + ch / 2 + (1 - a) * 6 * S);
            RoundRect(chip, ch / 2, White(0.07f * a));
            Icon(FileGlyph(names[i]), chip.Left + 14 * S, chip.MidY, 11 * S, Fade(Fg2, a));
            Text(label, chip.Left + 25 * S, Base(chip.MidY, 11), _text, 11 * S, Fade(Fg, a));
            x += w + 6 * S;
        }
        if (extra > 0)
        {
            var chip = new SKRect(x, cy - ch / 2, x + extraW, cy + ch / 2);
            RoundRect(chip, ch / 2, White(0.07f));
            Text("+" + extra, chip.MidX, Base(chip.MidY, 11), _textSemi, 11 * S, Fg2, SKTextAlign.Center);
        }

        // ---- buttons ----
        float bh = 38 * S, by = b.Bottom - pad - bh - 6 * S;
        float bw = (b.Width - pad * 2 - 10 * S) / 2;
        float lift = (1 - appear) * 8 * S;
        var no = new SKRect(b.Left + pad, by + lift, b.Left + pad + bw, by + bh + lift);
        var yes = new SKRect(no.Right + 10 * S, by + lift, b.Right - pad, by + bh + lift);
        bool hotYes = Hot(yes);
        RoundRect(no, bh / 2, White(Hot(no) ? 0.15f : 0.10f));
        RoundRect(yes, bh / 2, hotYes ? Lerp(tint, SKColors.White, 0.12f) : tint);
        AddRegion(no, () => _act.AnswerIncoming(false), radius: bh / 2, hover: false);
        AddRegion(yes, () => _act.AnswerIncoming(true), radius: bh / 2, hover: false);
        Text(Loc.T("ls.decline"), no.MidX, Base(no.MidY, 13), _textSemi, 13 * S, Fg, SKTextAlign.Center);
        var dark = qs ? new SKColor(8, 28, 14) : SKColors.White;
        string acc = Loc.T("ls.accept");
        float accW = Measure(acc, _textSemi, 13 * S) + 20 * S;
        Icon("\uE73E", yes.MidX - accW / 2 + 6 * S, yes.MidY, 12 * S, dark);
        Text(acc, yes.MidX - accW / 2 + 20 * S, Base(yes.MidY, 13), _textSemi, 13 * S, dark);

        // ---- countdown to the automatic decline ----
        float left = 1f - (float)Math.Clamp((DateTime.UtcNow - req.CreatedUtc).TotalSeconds / IncomingRequest.TimeoutSec, 0, 1);
        float barY = b.Bottom - pad + 4 * S;
        var track = new SKRect(b.Left + pad + 20 * S, barY - 1.5f * S, b.Right - pad - 20 * S, barY + 1.5f * S);
        RoundRect(track, 1.5f * S, White(0.08f));
        RoundRect(new SKRect(track.Left, track.Top, track.Left + track.Width * left, track.Bottom), 1.5f * S, tint.WithAlpha(150));
        RequestWake(0.25f);
    }

    private static string FileGlyph(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".heic" or ".bmp" => "\uEB9F",
        ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" => "\uE714",
        ".mp3" or ".m4a" or ".wav" or ".flac" or ".ogg" => "\uE8D6",
        ".zip" or ".rar" or ".7z" or ".apk" => "\uE7B8",
        _ => "\uE8A5",
    };

    private static string FormatBytes(long n)
    {
        if (n >= 1L << 30) return (n / (double)(1L << 30)).ToString("0.0", Culture) + " GB";
        if (n >= 1L << 20) return (n / (double)(1L << 20)).ToString("0.0", Culture) + " MB";
        if (n >= 1L << 10) return Math.Round(n / 1024.0).ToString("0", Culture) + " KB";
        return n + " B";
    }

    private void AddDragOutRegion(SKRect local, Action onClick, Action onDragOut)
    {
        if (!_interactive || !InRegionClip(local)) return;
        _regions.Add(new HitRegion { Rect = _c.TotalMatrix.MapRect(local), OnClick = onClick, OnDragOut = onDragOut });
    }
}
