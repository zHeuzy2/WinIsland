using SkiaSharp;
using WinIsland.Services;

namespace WinIsland;

/// <summary>
/// The AI assistant tab: chat list with Markdown answers, quick actions for
/// the clipboard, and the prompt field. Also the assistant section of Settings.
/// </summary>
public sealed partial class Renderer
{
    private const string RobotGlyph = "\uE99A";
    private const float AiBody = 13.5f, AiLineH = 19.5f;

    private SKTypeface? _italic, _mono;
    private SKTypeface ItalicFace => _italic ??= LoadSlanted();
    private SKTypeface MonoFace => _mono ??= LoadMono();

    private static SKTypeface LoadSlanted()
    {
        var tf = SKTypeface.FromFamilyName("Segoe UI Variable Text", SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Italic);
        if (tf != null && tf.FamilyName.StartsWith("Segoe UI Variable", StringComparison.OrdinalIgnoreCase)) return tf;
        return SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Italic) ?? SKTypeface.Default;
    }

    private static SKTypeface LoadMono()
    {
        foreach (var fam in new[] { "Cascadia Mono", "Cascadia Code", "Consolas" })
        {
            var tf = SKTypeface.FromFamilyName(fam);
            if (tf != null && tf.FamilyName.Equals(fam, StringComparison.OrdinalIgnoreCase)) return tf;
        }
        return SKTypeface.FromFamilyName("Courier New") ?? SKTypeface.Default;
    }

    // =====================================================================
    // Assistant view
    // =====================================================================

    private void DrawAssistant(SKRect b)
    {
        if (_state.AiSettingsOpen) { DrawAiSettingsPage(b); return; }
        var ai = _state.Ai;
        if (Layout.AssistantCompact(_state)) { DrawPromptBar(b, ai); return; }
        float padX = 18 * S;

        // ---- header: robot, title, provider chip; settings and new chat ----
        float headCy = b.Top + 22 * S;
        Icon(RobotGlyph, b.Left + padX + 8 * S, headCy, 15 * S, Accent);
        string title = Loc.T("tab.assistant");
        float tx = b.Left + padX + 24 * S;
        Text(title, tx, Base(headCy, 15), _textSemi, 15 * S, Fg);
        string prov = ProviderLabel();
        float cx0 = tx + Measure(title, _textSemi, 15 * S) + 8 * S;
        float cw = Measure(prov, _textSemi, 10.5f * S) + 14 * S;
        RoundRect(new SKRect(cx0, headCy - 9 * S, cx0 + cw, headCy + 9 * S), 9 * S, White(0.08f));
        Text(prov, cx0 + cw / 2, Base(headCy, 10.5f), _textSemi, 10.5f * S, Fg2, SKTextAlign.Center);
        float nx = b.Right - padX - 6 * S;
        Icon("\uE710", nx, headCy, 12 * S, Fg2);
        AddRegion(new SKRect(nx - 15 * S, headCy - 15 * S, nx + 15 * S, headCy + 15 * S), () => _act.AiNewChat(), radius: 15 * S);
        float gx = nx - 32 * S;
        Icon(GearGlyph, gx, headCy, 13 * S, Fg2);
        AddRegion(new SKRect(gx - 15 * S, headCy - 15 * S, gx + 15 * S, headCy + 15 * S), () => _act.AiToggleSettings(), radius: 15 * S);

        // ---- prompt field (grows up to 4 lines) ----
        float textL = b.Left + 12 * S + 16 * S, textR = b.Right - 12 * S - 44 * S;
        var inputLines = WrapIndexed(_state.AiInput.Text, _text, AiBody * S, textR - textL);
        int shown = Math.Clamp(inputLines.Count, 1, 4);
        SetInputLines(shown);
        float fieldH = Anim("ai.field.h", 20 * S + shown * AiLineH * S, 22);
        var field = new SKRect(b.Left + 12 * S, b.Bottom - 8 * S - fieldH, b.Right - 12 * S, b.Bottom - 8 * S);
        DrawPromptField(field, field.Left, textL, textR, inputLines, ai);

        // ---- conversation ----
        var area = new SKRect(b.Left, b.Top + 42 * S, b.Right, field.Top - 6 * S);
        DrawConversation(area, ai, padX);
    }

    private const string GearGlyph = "\uE713";

    /// <summary>
    /// Publishes how many lines the prompt shows. The island's height is
    /// read from it, so a change asks for another frame to resize the pill.
    /// </summary>
    private void SetInputLines(int lines)
    {
        if (_state.AiInputLines == lines) return;
        _state.AiInputLines = lines;
        _animating = true;
    }

    private string ProviderLabel()
    {
        var st = _state.Settings;
        var info = AiCatalog.Get(st.AiProvider);
        string label = st.AiProvider switch
        {
            AiProvider.Claude => "Claude",
            AiProvider.Api => AiCatalog.ActiveAccount(st, AiProvider.Api) is { } a && !string.IsNullOrWhiteSpace(a.ApiModel)
                ? Truncate(a.ApiModel.Trim(), _textSemi, 10.5f * S, 120 * S) : "API",
            AiProvider.Acp => AiCatalog.SplitCommand(st.AiAcpCommand).exe is { Length: > 0 } exe ? Path.GetFileNameWithoutExtension(exe) : "ACP",
            _ => info.Name,
        };
        // Which account of the pool answers, when there is a choice.
        var accounts = AiCatalog.AccountsFor(st, st.AiProvider);
        var active = AiCatalog.ActiveAccount(st, st.AiProvider);
        if (accounts.Count > 1 && active != null)
            label += " · " + Truncate(AiCatalog.DisplayName(active, accounts.IndexOf(active)), _textSemi, 10.5f * S, 90 * S);
        return label;
    }

    private void DrawPromptField(SKRect field, float focusLeft, float textL, float textR, List<(int start, int len)> lines, AiSnapshot ai)
    {
        bool focused = _state.FocusId == "ai";
        float f = Anim("ai.focus", focused ? 1 : 0, 14);
        float rad = Math.Min(field.Height / 2, 20 * S);
        RoundRect(field, rad, White(0.075f + 0.035f * f));
        if (f > 0.01f)
        {
            using var ring = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1.2f * S, Color = Accent.WithAlpha((byte)(120 * f)) };
            _c.DrawRoundRect(SKRect.Inflate(field, -0.6f * S, -0.6f * S), rad, rad, ring);
        }
        AddRegion(new SKRect(focusLeft, field.Top, textR + 2 * S, field.Bottom), () => _act.AiFocusInput(), radius: rad, hover: !focused);

        string text = _state.AiInput.Text;
        float lineH = AiLineH * S, size = AiBody * S;
        int first = Math.Max(0, lines.Count - 4);
        float top = field.Top + 10 * S;
        if (text.Length == 0)
        {
            Text(Loc.T("ai.placeholder"), textL, top + lineH / 2 + size * 0.35f, _text, size, Fg3);
            // Right of the placeholder: the shortcut while closed, the service while typing.
            string hint = !focused && _state.Settings.AiHotkey && _state.AiHotkeyOk ? Loc.T("ai.hotkey.hint")
                : focused ? ProviderLabel() : "";
            if (hint.Length > 0)
                Text(Truncate(hint, _text, 11 * S, (textR - textL) * 0.45f), textR - 4 * S, top + lineH / 2 + 11 * S * 0.35f, _text, 11 * S, White(0.28f), SKTextAlign.Right);
        }
        else
        {
            _c.Save();
            _c.ClipRect(new SKRect(field.Left, field.Top + 4 * S, field.Right, field.Bottom - 4 * S));
            for (int i = first; i < lines.Count; i++)
            {
                var (s0, n) = lines[i];
                float y = top + (i - first) * lineH;
                Text(text.Substring(s0, n).TrimEnd('\n'), textL, y + lineH / 2 + size * 0.35f, _text, size, Fg);
            }
            _c.Restore();
        }

        if (focused)
        {
            if (((int)(_time * 2) & 1) == 0)
            {
                int caret = Math.Clamp(_state.AiInput.Caret, 0, text.Length);
                int li = lines.Count - 1;
                for (int i = 0; i < lines.Count; i++)
                    if (caret >= lines[i].start && caret <= lines[i].start + lines[i].len) { li = i; break; }
                if (li >= first)
                {
                    float x = textL + (lines.Count == 0 ? 0 : Measure(text.Substring(lines[li].start, caret - lines[li].start).TrimEnd('\n'), _text, size));
                    float y = top + (li - first) * lineH;
                    using var cp = new SKPaint { IsAntialias = true, Color = Accent, StrokeWidth = 2 * S };
                    _c.DrawLine(x + 1 * S, y + 3 * S, x + 1 * S, y + lineH - 3 * S, cp);
                }
            }
            RequestWake(0.5f - (float)(_time % 0.5));
        }

        // Send / stop button.
        float bx = field.Right - 22 * S;
        float by = field.Bottom - Math.Min(field.Height, 40 * S) / 2;
        float r = 14 * S;
        if (ai.Busy)
        {
            Circle(bx, by, r, White(0.16f));
            RoundRect(new SKRect(bx - 4.5f * S, by - 4.5f * S, bx + 4.5f * S, by + 4.5f * S), 1.5f * S, Fg);
            AddRegion(new SKRect(bx - r - 4 * S, by - r - 4 * S, bx + r + 4 * S, by + r + 4 * S), () => _act.AiStop(), radius: r + 4 * S, hover: false);
        }
        else
        {
            bool can = text.Trim().Length > 0;
            float on = Anim("ai.send.on", can ? 1 : 0, 16);
            Circle(bx, by, r, Lerp(White(0.1f), Accent, on));
            DrawUpArrow(bx, by, 5.5f * S, Lerp(Fg3, OnColor(Accent), on));
            if (can) AddRegion(new SKRect(bx - r - 4 * S, by - r - 4 * S, bx + r + 4 * S, by + r + 4 * S), () => _act.AiSend(), radius: r + 4 * S, hover: false);
        }
    }

    private void DrawUpArrow(float cx, float cy, float s, SKColor col)
    {
        using var p = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 2 * S, Color = col, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        _c.DrawLine(cx, cy + s, cx, cy - s, p);
        using var path = new SKPath();
        path.MoveTo(cx - s * 0.85f, cy - s * 0.1f);
        path.LineTo(cx, cy - s);
        path.LineTo(cx + s * 0.85f, cy - s * 0.1f);
        _c.DrawPath(path, p);
    }

    /// <summary>
    /// The assistant before a conversation: just the prompt, with the
    /// settings gear on its left and, when the clipboard has text, a button that
    /// unfolds the quick actions under it.
    /// </summary>
    private void DrawPromptBar(SKRect b, AiSnapshot ai)
    {
        float pad = Layout.AiBarPad * S;
        bool hasClip = !string.IsNullOrWhiteSpace(_state.ClipText);
        float clipW = hasClip ? 32 * S : 0;
        float left = b.Left + pad, right = b.Right - pad;
        float textL = left + 40 * S, textR = right - 44 * S - clipW;
        var inputLines = WrapIndexed(_state.AiInput.Text, _text, AiBody * S, textR - textL);
        int shown = Math.Clamp(inputLines.Count, 1, 4);
        SetInputLines(shown);
        float fieldH = Anim("ai.field.h", (Layout.AiFieldBase + shown * Layout.AiLine) * S, 22);
        var field = new SKRect(left, b.Top + pad, right, b.Top + pad + fieldH);
        DrawPromptField(field, left + 36 * S, textL, textR, inputLines, ai);

        // Buttons line up with the send button (the last line of a tall prompt).
        float by = field.Bottom - Math.Min(field.Height, 40 * S) / 2;
        float gx = left + 20 * S;
        Icon(GearGlyph, gx, by, 14 * S, Fg2);
        AddRegion(new SKRect(gx - 15 * S, by - 15 * S, gx + 15 * S, by + 15 * S), () => _act.AiToggleSettings(), radius: 15 * S);

        if (!hasClip) return;
        bool menu = Layout.AiClipMenuOn(_state);
        float cx = textR + 18 * S;
        if (menu) Circle(cx, by, 14 * S, Accent.WithAlpha(50));
        Icon("\uE77F", cx, by, 13 * S, menu ? Accent : Fg2);
        AddRegion(new SKRect(cx - 14 * S, by - 15 * S, cx + 14 * S, by + 15 * S), () => _act.AiToggleClipMenu(), radius: 14 * S);

        float rowA = Anim("ai.clip.row", menu ? 1 : 0, 18);
        if (rowA < 0.01f) return;
        var acts = new[] { ("summarize", "\uE8FD"), ("translate", "\uE8C1"), ("explain", "\uE897") };
        float gap = 8 * S, h = 30 * S;
        var widths = acts.Select(a => Measure(Loc.T("ai.act." + a.Item1), _textSemi, 12.5f * S) + 42 * S).ToArray();
        float x = left + 2 * S, cy = field.Bottom + Layout.AiClipRowH * S / 2;
        BeginLayer(rowA, 0, new SKRect(b.Left, field.Bottom, b.Right, b.Bottom));
        for (int i = 0; i < acts.Length; i++)
        {
            var (kind, glyph) = acts[i];
            var chip = new SKRect(x, cy - h / 2, x + widths[i], cy + h / 2);
            RoundRect(chip, h / 2, White(0.09f));
            Icon(glyph, chip.Left + 16 * S, cy, 11.5f * S, Accent);
            Text(Loc.T("ai.act." + kind), chip.Left + 29 * S, Base(cy, 12.5f), _textSemi, 12.5f * S, Fg);
            if (menu) AddRegion(chip, () => _act.AiQuickAction(kind), radius: h / 2);
            x += widths[i] + gap;
        }
        _c.Restore();
    }

    // ---- conversation list ----

    private enum AiItemKind { User, Answer, Partial, Thinking, Error }
    private readonly record struct AiItem(AiItemKind Kind, string Text, float H, MdLayout? Md, List<string>? Lines, float W);

    private void DrawConversation(SKRect area, AiSnapshot ai, float padX)
    {
        float contentW = area.Width - 2 * padX;
        float gap = 14 * S;
        var items = new List<AiItem>();

        foreach (var m in ai.Messages)
        {
            if (m.User)
            {
                string shownText = m.Label ?? m.Text;
                var (lines, w) = BubbleLines(shownText, contentW * 0.82f - 24 * S);
                items.Add(new AiItem(AiItemKind.User, m.Text, lines.Count * 18 * S + 16 * S, null, lines, w));
            }
            else
            {
                var md = LayoutMarkdown(m.Text, contentW);
                items.Add(new AiItem(AiItemKind.Answer, m.Text, md.Height + 26 * S, md, null, 0));
            }
        }
        if (ai.Status == AiStatus.Streaming && ai.Partial.Length > 0)
        {
            var md = LayoutMarkdown(ai.Partial, contentW);
            items.Add(new AiItem(AiItemKind.Partial, ai.Partial, md.Height + 8 * S, md, null, 0));
        }
        else if (ai.Busy)
        {
            items.Add(new AiItem(AiItemKind.Thinking, "", 24 * S, null, null, 0));
        }
        if (ai.Error != null)
        {
            var lines = Wrap(ai.Error, _text, 12.5f * S, contentW - 46 * S);
            items.Add(new AiItem(AiItemKind.Error, ai.Error, lines.Count * 17 * S + 52 * S, null, lines, 0));
        }

        float total = 6 * S;
        foreach (var it in items) total += it.H + gap;

        // Stick to the newest message unless the user scrolled up to read.
        int vi = (int)ViewKind.Assistant;
        float max = Math.Max(0, total - area.Height);
        if (_state.Scroll[vi] >= _maxScroll[vi] - 6 * S) _state.Scroll[vi] = max;

        float scroll = BeginScroll(ViewKind.Assistant, area, total);
        float y = area.Top + 6 * S - scroll;
        float left = area.Left + padX, right = area.Right - padX;
        foreach (var it in items)
        {
            if (y + it.H >= area.Top - 4 * S && y <= area.Bottom + 4 * S)
            {
                switch (it.Kind)
                {
                    case AiItemKind.User: DrawUserBubble(it, right, y); break;
                    case AiItemKind.Answer:
                    case AiItemKind.Partial: DrawAnswer(it, left, y, area); break;
                    case AiItemKind.Thinking: DrawThinking(left, y); break;
                    case AiItemKind.Error: DrawAiError(it, left, right, y); break;
                }
            }
            y += it.H + gap;
        }
        EndScroll(ViewKind.Assistant, area);
    }

    private (List<string> lines, float width) BubbleLines(string text, float maxW)
    {
        var lines = new List<string>();
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            var w = Wrap(para, _text, AiBody * S, maxW);
            if (w.Count == 0) lines.Add(""); else lines.AddRange(w);
        }
        if (lines.Count > 12) { lines = lines.Take(12).ToList(); lines[^1] = lines[^1] + "…"; }
        float width = 0;
        foreach (var l in lines) width = Math.Max(width, Measure(l, _text, AiBody * S));
        return (lines, Math.Min(width, maxW));
    }

    private void DrawUserBubble(AiItem it, float right, float y)
    {
        var r = new SKRect(right - it.W - 24 * S, y, right, y + it.H);
        RoundRect(r, Math.Min(16 * S, r.Height / 2), Accent.WithAlpha(235));
        var col = OnColor(Accent);
        float ly = y + 8 * S;
        foreach (var line in it.Lines!)
        {
            Text(line, r.Left + 12 * S, ly + 9 * S + AiBody * S * 0.35f, _text, AiBody * S, col);
            ly += 18 * S;
        }
    }

    private void DrawAnswer(AiItem it, float left, float y, SKRect area)
    {
        DrawMarkdown(it.Md!, left, y, area);
        if (it.Kind == AiItemKind.Partial)
        {
            // Pulsing dot after the last word while the answer streams in.
            float pulse = 0.45f + 0.55f * (0.5f + 0.5f * MathF.Sin((float)_time * 7f));
            Circle(left + it.Md!.EndX + 7 * S, y + it.Md.EndY - 5 * S, 3.5f * S, Accent.WithAlpha((byte)(255 * pulse)));
            RequestWake(1 / 30f);
            return;
        }
        // Copy button under the answer.
        float cy = y + it.Md!.Height + 13 * S;
        string label = Loc.T("ai.copy");
        float w = Measure(label, _textSemi, 11 * S) + 26 * S;
        var hit = new SKRect(left - 6 * S, cy - 11 * S, left - 6 * S + w, cy + 11 * S);
        Icon("\uE8C8", left + 5 * S, cy, 10.5f * S, Fg3);
        Text(label, left + 15 * S, Base(cy, 11), _textSemi, 11 * S, Fg3);
        string text = it.Text;
        AddRegion(hit, () => _act.AiCopy(text), radius: 11 * S);
    }

    private void DrawThinking(float left, float y)
    {
        float cy = y + 12 * S;
        string label = Loc.T("ai.thinking");
        Text(label, left, Base(cy, 13), _text, 13 * S, Fg2);
        float x = left + Measure(label, _text, 13 * S) + 8 * S;
        for (int i = 0; i < 3; i++)
        {
            float a = 0.25f + 0.75f * Clamp01(0.5f + 0.5f * MathF.Sin((float)_time * 6f - i * 0.9f));
            Circle(x + i * 8 * S, cy + 2 * S, 2.4f * S, White(0.75f * a));
        }
        // The pool moved on to another account.
        if (_state.Ai.Note is { Length: > 0 } note)
            Text(Truncate(note, _text, 11.5f * S, 300 * S), x + 30 * S, Base(cy, 11.5f), _text, 11.5f * S, Fg3);
        RequestWake(1 / 30f);
    }

    private void DrawAiError(AiItem it, float left, float right, float y)
    {
        var card = new SKRect(left, y, right, y + it.H);
        RoundRect(card, 12 * S, Danger.WithAlpha(34));
        Icon("\uE783", left + 16 * S, y + 18 * S, 13 * S, Danger);
        float ly = y + 18 * S;
        foreach (var line in it.Lines!)
        {
            Text(line, left + 34 * S, ly + 12.5f * S * 0.35f, _text, 12.5f * S, Fg);
            ly += 17 * S;
        }
        TextButton(Loc.T("ai.retry"), left + 34 * S, card.Bottom - 17 * S, _textSemi, Accent, SKTextAlign.Left, () => _act.AiRetry());
    }

    /// <summary>Wraps text, keeping hard line breaks, and returns (start, length) of each line.</summary>
    private List<(int start, int len)> WrapIndexed(string text, SKTypeface tf, float size, float maxW)
    {
        if (_wrapIdxKey.text == text && _wrapIdxKey.w == (int)maxW && _wrapIdxCache != null) return _wrapIdxCache;
        var lines = WrapIndexedCore(text, tf, size, maxW);
        _wrapIdxKey = (text, (int)maxW);
        _wrapIdxCache = lines;
        return lines;
    }

    private (string text, int w) _wrapIdxKey = ("\0", 0);
    private List<(int, int)>? _wrapIdxCache;

    private List<(int start, int len)> WrapIndexedCore(string text, SKTypeface tf, float size, float maxW)
    {
        var result = new List<(int, int)>();
        int lineStart = 0, lastBreak = -1;
        float lineW = 0;
        int i = 0;
        while (i < text.Length)
        {
            char ch = text[i];
            if (ch == '\n')
            {
                result.Add((lineStart, i + 1 - lineStart));
                lineStart = i + 1; lastBreak = -1; lineW = 0; i++;
                continue;
            }
            int step = char.IsHighSurrogate(ch) && i + 1 < text.Length ? 2 : 1;
            float cw = Measure(text.Substring(i, step), tf, size);
            if (lineW + cw > maxW && i > lineStart)
            {
                int cut = lastBreak > lineStart ? lastBreak : i;
                result.Add((lineStart, cut - lineStart));
                lineStart = cut; lastBreak = -1;
                lineW = cut < i ? Measure(text[cut..i], tf, size) : 0;
                continue;
            }
            lineW += cw;
            if (ch == ' ') lastBreak = i + 1;
            i += step;
        }
        result.Add((lineStart, text.Length - lineStart));
        return result;
    }

    // =====================================================================
    // Markdown (the subset chat answers use)
    // =====================================================================

    [Flags]
    private enum MdStyle { None = 0, Bold = 1, Italic = 2, Code = 4, Link = 8 }

    private readonly record struct MdSpan(string Text, MdStyle Style);

    private enum MdKind { Para, Heading, Bullet, Number, Code, Quote, Rule }

    private sealed class MdBlock
    {
        public MdKind Kind;
        public int Level;            // heading level or list indent
        public string Marker = "";   // "1." for numbered items
        public List<MdSpan> Spans = new();
        public List<string> Code = new();
    }

    private readonly record struct MdPiece(float X, float Baseline, string Text, SKTypeface Face, float Size, SKColor Color, bool Underline);

    private sealed class MdLayout
    {
        public float Height;
        public float EndX, EndY;     // end of the last text (for the streaming dot)
        public readonly List<MdPiece> Pieces = new();
        public readonly List<(SKRect rect, float radius, SKColor color)> Boxes = new();
    }

    private readonly Dictionary<(string, int), MdLayout> _mdCache = new();

    private MdLayout LayoutMarkdown(string text, float width)
    {
        var key = (text, (int)width);
        if (_mdCache.TryGetValue(key, out var hit)) return hit;
        var layout = BuildMarkdown(ParseMarkdown(text), width);
        if (_mdCache.Count > 48) _mdCache.Clear();
        _mdCache[key] = layout;
        return layout;
    }

    private static List<MdBlock> ParseMarkdown(string text)
    {
        var blocks = new List<MdBlock>();
        var lines = text.Replace("\r", "").Split('\n');
        var para = new List<string>();

        void FlushPara()
        {
            if (para.Count == 0) return;
            blocks.Add(new MdBlock { Kind = MdKind.Para, Spans = ParseInline(string.Join("\n", para)) });
            para.Clear();
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i];
            string t = raw.Trim();
            if (t.StartsWith("```"))
            {
                FlushPara();
                var code = new MdBlock { Kind = MdKind.Code };
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith("```"); i++) code.Code.Add(lines[i].Replace("\t", "    "));
                while (code.Code.Count > 0 && code.Code[^1].Trim().Length == 0) code.Code.RemoveAt(code.Code.Count - 1);
                blocks.Add(code);
                continue;
            }
            if (t.Length == 0) { FlushPara(); continue; }

            int indent = 0;
            while (indent < raw.Length && raw[indent] == ' ') indent++;

            int hashes = 0;
            while (hashes < t.Length && t[hashes] == '#') hashes++;
            if (hashes is >= 1 and <= 6 && hashes < t.Length && t[hashes] == ' ')
            {
                FlushPara();
                blocks.Add(new MdBlock { Kind = MdKind.Heading, Level = hashes, Spans = ParseInline(t[(hashes + 1)..].Trim()) });
                continue;
            }
            if (t.Length >= 3 && (t.All(c => c == '-') || t.All(c => c == '*') || t.All(c => c == '_')))
            {
                FlushPara();
                blocks.Add(new MdBlock { Kind = MdKind.Rule });
                continue;
            }
            if (t.Length > 2 && (t[0] == '-' || t[0] == '*' || t[0] == '+') && t[1] == ' ')
            {
                FlushPara();
                blocks.Add(new MdBlock { Kind = MdKind.Bullet, Level = Math.Min(3, indent / 2), Spans = ParseInline(t[2..].Trim()) });
                continue;
            }
            int d = 0;
            while (d < t.Length && char.IsDigit(t[d])) d++;
            if (d is > 0 and < 4 && d + 1 < t.Length && (t[d] == '.' || t[d] == ')') && t[d + 1] == ' ')
            {
                FlushPara();
                blocks.Add(new MdBlock { Kind = MdKind.Number, Level = Math.Min(3, indent / 2), Marker = t[..d] + ".", Spans = ParseInline(t[(d + 2)..].Trim()) });
                continue;
            }
            if (t.StartsWith('>'))
            {
                FlushPara();
                blocks.Add(new MdBlock { Kind = MdKind.Quote, Spans = ParseInline(t.TrimStart('>').Trim()) });
                continue;
            }
            para.Add(t);
        }
        FlushPara();
        return blocks;
    }

    private static List<MdSpan> ParseInline(string s)
    {
        var spans = new List<MdSpan>();
        var sb = new System.Text.StringBuilder();
        var style = MdStyle.None;

        void Flush()
        {
            if (sb.Length == 0) return;
            spans.Add(new MdSpan(sb.ToString(), style));
            sb.Clear();
        }

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < s.Length && "*_`[]\\#".IndexOf(s[i + 1]) >= 0) { sb.Append(s[++i]); continue; }
            if (c == '`')
            {
                int end = s.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    Flush();
                    spans.Add(new MdSpan(s[(i + 1)..end], style | MdStyle.Code));
                    i = end;
                    continue;
                }
            }
            if ((c == '*' || c == '_') && i + 1 < s.Length && s[i + 1] == c)
            {
                Flush();
                style ^= MdStyle.Bold;
                i++;
                continue;
            }
            if (c == '*' || c == '_')
            {
                bool opening = (style & MdStyle.Italic) == 0;
                char prev = i > 0 ? s[i - 1] : ' ', next = i + 1 < s.Length ? s[i + 1] : ' ';
                bool ok = opening ? !char.IsWhiteSpace(next) && (c == '*' || !char.IsLetterOrDigit(prev))
                                  : !char.IsWhiteSpace(prev) && (c == '*' || !char.IsLetterOrDigit(next));
                if (ok) { Flush(); style ^= MdStyle.Italic; continue; }
            }
            if (c == '[')
            {
                int close = s.IndexOf("](", i + 1, StringComparison.Ordinal);
                int paren = close > 0 ? s.IndexOf(')', close + 2) : -1;
                if (close > i && paren > close)
                {
                    Flush();
                    spans.Add(new MdSpan(s[(i + 1)..close], style | MdStyle.Link));
                    i = paren;
                    continue;
                }
            }
            sb.Append(c);
        }
        Flush();
        return spans;
    }

    private MdLayout BuildMarkdown(List<MdBlock> blocks, float width)
    {
        var L = new MdLayout();
        float y = 0;
        float size = AiBody * S, lineH = AiLineH * S;
        for (int bi = 0; bi < blocks.Count; bi++)
        {
            var bl = blocks[bi];
            if (bi > 0) y += bl.Kind is MdKind.Bullet or MdKind.Number && blocks[bi - 1].Kind is MdKind.Bullet or MdKind.Number ? 3 * S : 9 * S;
            switch (bl.Kind)
            {
                case MdKind.Para:
                    y = Flow(L, bl.Spans, 0, width, y, size, lineH, Fg, false);
                    break;
                case MdKind.Heading:
                {
                    float hs = (bl.Level <= 2 ? 16 : 14.5f) * S;
                    if (bi > 0) y += 3 * S;
                    y = Flow(L, bl.Spans, 0, width, y, hs, hs * 1.4f, Fg, true);
                    break;
                }
                case MdKind.Bullet:
                case MdKind.Number:
                {
                    float ind = bl.Level * 16 * S;
                    string marker = bl.Kind == MdKind.Bullet ? (bl.Level == 0 ? "\u2022" : "\u25E6") : bl.Marker;
                    float mw = bl.Kind == MdKind.Bullet ? 14 * S : Math.Max(18 * S, Measure(marker, _textSemi, size) + 6 * S);
                    L.Pieces.Add(new MdPiece(ind + (bl.Kind == MdKind.Bullet ? 3 * S : 0), y + lineH / 2 + size * 0.35f, marker,
                        bl.Kind == MdKind.Bullet ? _text : _textSemi, size, bl.Kind == MdKind.Bullet ? Accent : Fg2, false));
                    y = Flow(L, bl.Spans, ind + mw, width - ind - mw, y, size, lineH, Fg, false);
                    break;
                }
                case MdKind.Quote:
                {
                    float top = y;
                    y = Flow(L, bl.Spans, 14 * S, width - 14 * S, y, size, lineH, Fg2, false);
                    L.Boxes.Add((new SKRect(2 * S, top + 2 * S, 5 * S, y - 2 * S), 1.5f * S, White(0.25f)));
                    break;
                }
                case MdKind.Rule:
                    L.Boxes.Add((new SKRect(0, y + 6 * S, width, y + 6 * S + Math.Max(1, 0.8f * S)), 0, White(0.14f)));
                    y += 12 * S;
                    break;
                case MdKind.Code:
                {
                    float cs = 12 * S, ch = 17 * S, pad = 10 * S;
                    float top = y;
                    y += pad;
                    foreach (var codeLine in bl.Code)
                    {
                        foreach (var part in BreakChars(codeLine, MonoFace, cs, width - 2 * pad))
                        {
                            if (part.Length > 0) L.Pieces.Add(new MdPiece(pad, y + ch / 2 + cs * 0.35f, part, MonoFace, cs, new SKColor(225, 228, 235), false));
                            y += ch;
                        }
                    }
                    if (bl.Code.Count == 0) y += ch;
                    y += pad;
                    L.Boxes.Add((new SKRect(0, top, width, y), 10 * S, White(0.07f)));
                    L.EndX = width - pad; L.EndY = y - pad;
                    break;
                }
            }
        }
        L.Height = Math.Max(lineH, y);
        return L;
    }

    /// <summary>Lays inline spans out in lines; returns the y below the last line.</summary>
    private float Flow(MdLayout L, List<MdSpan> spans, float x0, float maxW, float y, float size, float lineH, SKColor baseColor, bool heading)
    {
        float x = x0;
        float baseline() => y + lineH / 2 + size * 0.35f;
        bool any = false;

        foreach (var span in spans)
        {
            var face = Face(span.Style, heading);
            float fs = (span.Style & MdStyle.Code) != 0 ? size * 0.9f : size;
            var color = (span.Style & MdStyle.Link) != 0 ? Accent : (span.Style & MdStyle.Code) != 0 ? new SKColor(235, 238, 245) : baseColor;
            foreach (var tok in Tokens(span.Text))
            {
                if (tok == "\n") { y += lineH; x = x0; continue; }
                float w = Measure(tok, face, fs);
                float wTrim = tok.EndsWith(' ') ? Measure(tok.TrimEnd(), face, fs) : w;
                if (x > x0 && x + wTrim > x0 + maxW)
                {
                    y += lineH; x = x0;
                    if (tok.Trim().Length == 0) continue;
                }
                if (wTrim > maxW)
                {
                    // A single word longer than the line (URLs): break it by characters.
                    var parts = BreakChars(tok, face, fs, maxW);
                    for (int p = 0; p < parts.Count; p++)
                    {
                        if (p > 0) { y += lineH; x = x0; }
                        AddPiece(L, x, baseline(), parts[p], face, fs, color, span.Style, lineH, y);
                        x += Measure(parts[p], face, fs);
                    }
                    any = true;
                    continue;
                }
                AddPiece(L, x, baseline(), tok, face, fs, color, span.Style, lineH, y);
                x += w;
                any = true;
            }
        }
        L.EndX = x; L.EndY = y + lineH / 2 + size * 0.2f;
        return any || spans.Count > 0 ? y + lineH : y;
    }

    private void AddPiece(MdLayout L, float x, float baseline, string text, SKTypeface face, float size, SKColor color, MdStyle style, float lineH, float lineTop)
    {
        if ((style & MdStyle.Code) != 0 && text.Trim().Length > 0)
        {
            float w = Measure(text.TrimEnd(), face, size);
            L.Boxes.Add((new SKRect(x - 2.5f * S, lineTop + 2.5f * S, x + w + 2.5f * S, lineTop + lineH - 2.5f * S), 4 * S, White(0.11f)));
        }
        L.Pieces.Add(new MdPiece(x, baseline, text, face, size, color, (style & MdStyle.Link) != 0));
    }

    private SKTypeface Face(MdStyle st, bool heading)
    {
        if ((st & MdStyle.Code) != 0) return MonoFace;
        if (heading || (st & MdStyle.Bold) != 0) return _textSemi;
        if ((st & MdStyle.Italic) != 0) return ItalicFace;
        return _text;
    }

    /// <summary>Words with their trailing space, hard breaks as "\n", CJK one character at a time.</summary>
    private static IEnumerable<string> Tokens(string s)
    {
        var sb = new System.Text.StringBuilder();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext())
        {
            string el = e.GetTextElement();
            if (el == "\n")
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                yield return "\n";
                continue;
            }
            bool cjk = IsCjk(el);
            if (cjk && sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
            sb.Append(el);
            if (el == " " || cjk) { yield return sb.ToString(); sb.Clear(); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private List<string> BreakChars(string s, SKTypeface face, float size, float maxW)
    {
        var parts = new List<string>();
        if (s.Length == 0) { parts.Add(""); return parts; }
        var sb = new System.Text.StringBuilder();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext())
        {
            string el = e.GetTextElement();
            if (sb.Length > 0 && Measure(sb + el, face, size) > maxW) { parts.Add(sb.ToString()); sb.Clear(); }
            sb.Append(el);
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        return parts;
    }

    private void DrawMarkdown(MdLayout L, float x, float y, SKRect clip)
    {
        foreach (var (r, rad, col) in L.Boxes)
        {
            var rr = new SKRect(r.Left + x, r.Top + y, r.Right + x, r.Bottom + y);
            if (rr.Bottom < clip.Top || rr.Top > clip.Bottom) continue;
            RoundRect(rr, rad, col);
        }
        foreach (var p in L.Pieces)
        {
            float by = p.Baseline + y;
            if (by < clip.Top - 4 * S || by - p.Size > clip.Bottom + 4 * S) continue;
            string t = p.Text.TrimEnd();
            if (t.Length == 0) continue;
            Text(t, x + p.X, by, p.Face, p.Size, p.Color);
            if (p.Underline)
            {
                using var u = new SKPaint { IsAntialias = true, Color = p.Color.WithAlpha(140), StrokeWidth = Math.Max(1, 0.9f * S) };
                _c.DrawLine(x + p.X, by + 2.5f * S, x + p.X + Measure(t, p.Face, p.Size), by + 2.5f * S, u);
            }
        }
    }

    // =====================================================================
    // Assistant settings page (the gear in the chat)
    // =====================================================================

    private readonly Dictionary<AiProvider, (bool found, string cmd, double at)> _cliCheck = new();

    /// <summary>Whether the service's program is installed (checked at most every 5 s).</summary>
    private bool CliInstalled(AiProvider p)
    {
        string cmd = p == AiProvider.Acp ? _state.Settings.AiAcpCommand : "";
        if (!_cliCheck.TryGetValue(p, out var c) || c.cmd != cmd || _time - c.at > 5)
            _cliCheck[p] = c = (AiService.FindCli(p, cmd) != null, cmd, _time);
        return c.found;
    }

    private float _aiSetContentH = 800;

    private void DrawAiSettingsPage(SKRect b)
    {
        var st = _state.Settings;
        var info = AiCatalog.Get(st.AiProvider);
        bool api = info.Kind == AiKind.Api;
        float rowH = RowH * S;

        // ---- header: back to the chat, title ----
        float headCy = b.Top + 22 * S;
        float bx = b.Left + 18 * S;
        string back = Loc.T("tab.assistant");
        float bw = Measure(back, _text, 14 * S);
        Icon("\uE76B", bx + 5 * S, headCy, 12 * S, Accent);
        Text(back, bx + 17 * S, Base(headCy, 14), _text, 14 * S, Accent);
        AddRegion(new SKRect(bx - 6 * S, headCy - 15 * S, bx + 23 * S + bw, headCy + 15 * S), () => _act.AiToggleSettings(), radius: 12 * S);
        string title = Loc.T("ai.settings");
        float titleX = Math.Max(b.MidX, bx + 23 * S + bw + 12 * S + Measure(title, _textSemi, 15 * S) / 2);
        Text(title, titleX, Base(headCy, 15), _textSemi, 15 * S, Fg, SKTextAlign.Center);

        var list = new SKRect(b.Left, b.Top + 42 * S, b.Right, b.Bottom);
        float scroll = BeginScroll(ViewKind.Assistant, list, _aiSetContentH, "aiset");
        float y = list.Top - scroll + 2 * S, startY = y;

        // ---- service ----
        y = SectionHeader(Loc.T("ai.section.service"), y, b);
        var svcs = AiCatalog.All;
        var card = Card(y, rowH * svcs.Length, b);
        for (int i = 0; i < svcs.Length; i++)
        {
            ServiceRow(card, y, svcs[i], svcs[i].Provider == st.AiProvider);
            y = i < svcs.Length - 1 ? NextRow(card, y) : y + rowH;
        }
        y += 22 * S;

        // ---- custom agent command ----
        if (st.AiProvider == AiProvider.Acp)
        {
            y = SectionHeader(Loc.T("ai.section.agent"), y, b);
            card = Card(y, rowH, b);
            EditRow(card, y, Loc.T("ai.cmd"), st.AiAcpCommand, "ai.cmd", "goose acp", false, "\uE756", IosIndigo);
            y += rowH;
            y = Footer(Loc.T("footer.ai.acp"), y, b);
        }

        // ---- accounts (the pool) ----
        var accounts = AiCatalog.AccountsFor(st, st.AiProvider);
        var active = AiCatalog.ActiveAccount(st, st.AiProvider);
        y = SectionHeader(Loc.T("ai.section.accounts"), y, b);
        card = Card(y, rowH * (accounts.Count + 1), b);
        for (int i = 0; i < accounts.Count; i++)
        {
            AccountRow(card, y, accounts[i], i, accounts[i] == active, api);
            y = NextRow(card, y);
        }
        ButtonRow(card, y, Loc.T("ai.acc.add"), Accent, () => _act.AiAddAccount(), icon: "\uE710", tile: IosGreen);
        y += rowH + 22 * S;

        // ---- the selected account ----
        if (active != null)
        {
            int idx = accounts.IndexOf(active);
            bool keyRow = !api && info.KeyEnv != null;
            bool canRemove = !(active.IsDefault && accounts.Count == 1);
            var picker = api ? ModelPicker() : default;
            int rows = 1 + (api ? 3 : 0) + (keyRow ? 1 : 0) + (api ? 0 : 1) + (canRemove ? 1 : 0);
            y = SectionHeader(Loc.T("ai.section.account"), y, b);
            card = Card(y, rowH * rows + PickerH(picker), b);

            EditRow(card, y, Loc.T("ai.acc.name"), active.Name, "ai.acc.name", AiCatalog.DisplayName(active, idx), false, "\uE8AC", IosGray);
            y = NextRow(card, y);
            if (api)
            {
                EditRow(card, y, Loc.T("ai.url"), active.ApiUrl, "ai.url", "https://api.openai.com/v1", false, "\uE71B", IosBlue);
                y = NextRow(card, y);
                EditRow(card, y, Loc.T("ai.model"), active.ApiModel, "ai.model",
                    Loc.T(_state.AiModels.Length > 0 ? "ai.choose" : "ai.notset"), false, "\uE950", IosTeal);
                y = DrawModelPicker(card, y + rowH, picker, active.ApiModel);
                Hline(card.Left + 52 * S, card.Right, y);
                EditRow(card, y, Loc.T("ai.key"), active.Key.Length > 0 ? "set" : "", "ai.key", Loc.T("ai.notset"), true, "\uE8D7", IosOrange);
                y += rowH;
            }
            else
            {
                if (keyRow)
                {
                    EditRow(card, y, Loc.T("ai.acc.apikey"), active.Key.Length > 0 ? "set" : "", "ai.key", Loc.T("ai.acc.optional"), true, "\uE8D7", IosOrange);
                    y = NextRow(card, y);
                }
                string login = Loc.T(st.AiProvider == AiProvider.Acp ? "ai.acc.terminal" : "ai.acc.login");
                ButtonRow(card, y, login, Accent, () => _act.AiLogin(), icon: "\uE756", tile: IosBlue);
                y += rowH;
            }
            if (canRemove)
            {
                Hline(card.Left, card.Right, y);
                bool confirm = _state.AiConfirmRemove == active.Id;
                string id = active.Id;
                ButtonRow(card, y, Loc.T(confirm ? "ai.acc.confirm" : "ai.acc.remove"), IosRed, () => _act.AiRemoveAccount(id), centered: true);
                y += rowH;
            }
            string footer = api ? Loc.T("footer.ai.api")
                : string.Format(Loc.T(active.Isolated ? "footer.ai.profile" : "footer.ai.pc"), ServiceName(info))
                  + (keyRow ? Loc.T("footer.ai.key") : "");
            y = Footer(footer, y, b);
        }
        else if (api)
        {
            y = Footer(Loc.T("footer.ai.api"), y - 22 * S, b);
        }

        // ---- model (one per CLI/agent service) ----
        if (!api)
        {
            st.AiServiceModels.TryGetValue(st.AiProvider.ToString(), out var model);
            model ??= "";
            var picker = ModelPicker();
            card = Card(y, rowH + PickerH(picker), b);
            EditRow(card, y, Loc.T("ai.model"), model, "ai.model", Loc.T("ai.default"), false, "\uE950", IosTeal);
            y = DrawModelPicker(card, y + rowH, picker, model);
            y += 22 * S;
        }

        // ---- options ----
        y = SectionHeader(Loc.T("ai.section.options"), y, b);
        card = Card(y, rowH * 2, b);
        SwitchRow(card, y, Loc.T("ai.failover"), st.AiFailover, () => _act.SetAiFailover(!st.AiFailover), "sw.aifail", "\uE895", IosGreen);
        y = NextRow(card, y);
        string hk = st.AiHotkey && !_state.AiHotkeyOk ? Loc.T("ai.hotkey.busy") : Loc.T("ai.hotkey");
        SwitchRow(card, y, hk, st.AiHotkey, () => _act.SetAiHotkey(!st.AiHotkey), "sw.aihk", "\uE765", IosIndigo);
        y += rowH;
        y = Footer(Loc.T("footer.ai.options"), y, b);

        _aiSetContentH = y - startY + 8 * S;
        EndScroll(ViewKind.Assistant, list, "aiset");
    }

    private static string ServiceName(AiServiceInfo s) => s.Provider switch
    {
        AiProvider.Api => Loc.T("ai.svc.api"),
        AiProvider.Acp => Loc.T("ai.svc.acp"),
        _ => s.Name,
    };

    private void ServiceRow(SKRect card, float y, AiServiceInfo svc, bool selected)
    {
        var row = RowRect(card, y);
        IconTile(card.Left + 14 * S, row.MidY, svc.Glyph, (SKColor)svc.Color);
        Text(ServiceName(svc), RowLabelX(card), Base(row.MidY, 14), _text, 14 * S, Fg);

        var st = _state.Settings;
        int stored = st.AiAccounts.Count(a => a.Provider == svc.Provider);
        string status;
        SKColor color = Fg3;
        if (svc.Kind == AiKind.Api)
            status = stored == 0 ? Loc.T("ai.api.none") : stored == 1 ? ApiHost(st.AiAccounts.First(a => a.Provider == svc.Provider)) : string.Format(Loc.T("ai.acc.count"), stored);
        else if (svc.Provider == AiProvider.Acp && string.IsNullOrWhiteSpace(st.AiAcpCommand))
            status = Loc.T("ai.notset");
        else if (!CliInstalled(svc.Provider))
        {
            status = Loc.T("ai.cli.missing");
            color = Danger.WithAlpha(210);
        }
        else
        {
            status = stored > 1 ? string.Format(Loc.T("ai.acc.count"), stored) : Loc.T("ai.cli.found");
            color = stored > 1 ? Fg3 : IosGreen;
        }

        float right = card.Right - 14 * S;
        if (selected)
        {
            Icon("\uE73E", card.Right - 20 * S, row.MidY, 12 * S, Accent);
            right = card.Right - 38 * S;
        }
        float maxW = right - RowLabelX(card) - Measure(ServiceName(svc), _text, 14 * S) - 16 * S;
        Text(Truncate(status, _text, 13 * S, maxW), right, Base(row.MidY, 13), _text, 13 * S, color, SKTextAlign.Right);
        var p = svc.Provider;
        AddRegion(SKRect.Inflate(row, -3 * S, -2 * S), () => _act.SetAiProvider(p), radius: 10 * S);
    }

    private void AccountRow(SKRect card, float y, AiAccount acc, int index, bool active, bool api)
    {
        var row = RowRect(card, y);
        bool pc = !acc.Isolated && !api;
        IconTile(card.Left + 14 * S, row.MidY, pc ? "\uE7F8" : "\uE77B", active ? Accent : IosGray);
        string name = AiCatalog.DisplayName(acc, index);
        Text(Truncate(name, _text, 14 * S, card.Width * 0.45f), RowLabelX(card), Base(row.MidY, 14), _text, 14 * S, Fg);

        string status = "";
        SKColor color = Fg3;
        if (_state.AiCooldowns.TryGetValue(acc.Id, out var until) && until > DateTime.UtcNow)
        {
            status = string.Format(Loc.T("ai.acc.resting"), until.ToLocalTime().ToString("HH:mm"));
            color = IosOrange;
            RequestWake((float)Math.Min(60, (until - DateTime.UtcNow).TotalSeconds + 0.5));
        }
        else if (api) status = acc.ApiModel.Length > 0 ? acc.ApiModel : ApiHost(acc);

        float right = card.Right - 14 * S;
        if (active)
        {
            Icon("\uE73E", card.Right - 20 * S, row.MidY, 12 * S, Accent);
            right = card.Right - 38 * S;
        }
        float maxW = right - RowLabelX(card) - Measure(name, _text, 14 * S) - 16 * S;
        if (status.Length > 0) Text(Truncate(status, _text, 13 * S, maxW), right, Base(row.MidY, 13), _text, 13 * S, color, SKTextAlign.Right);
        string id = acc.Id;
        AddRegion(SKRect.Inflate(row, -3 * S, -2 * S), () => _act.AiSelectAccount(id), radius: 10 * S);
    }

    private static string ApiHost(AiAccount a) =>
        Uri.TryCreate(a.ApiUrl.Trim(), UriKind.Absolute, out var u) ? u.Host : a.ApiUrl.Trim();

    // ---- model picker (suggestions under the model field) ----

    private readonly record struct Picker(List<string> Sugs, int More, bool Status);

    private const float SugH = 34;

    private Picker ModelPicker()
    {
        if (_state.FocusId != "ai.model") return new Picker(new List<string>(), 0, false);
        var (sugs, more) = ModelSuggestions();
        return new Picker(sugs, more, sugs.Count == 0 && _state.AiModelsStatus.Length > 0);
    }

    private float PickerH(Picker p) =>
        p.Sugs == null ? 0 : (p.Sugs.Count + (p.More > 0 ? 1 : 0) + (p.Status ? 1 : 0)) * SugH * S;

    private float DrawModelPicker(SKRect card, float y, Picker p, string current)
    {
        if (p.Sugs == null) return y;
        float sugH = SugH * S;
        foreach (var id in p.Sugs)
        {
            var r = new SKRect(card.Left, y, card.Right, y + sugH);
            bool cur = id == current;
            Text(Truncate(id, _text, 13 * S, r.Width - 92 * S), RowLabelX(card), Base(r.MidY, 13), _text, 13 * S, cur ? Accent : Fg);
            if (cur) Icon("\uE73E", card.Right - 20 * S, r.MidY, 11 * S, Accent);
            string pick = id;
            AddRegion(SKRect.Inflate(r, -4 * S, -1 * S), () => _act.PickModel(pick), radius: 8 * S);
            y += sugH;
        }
        if (p.More > 0)
        {
            Text(string.Format(Loc.T("ai.models.more"), p.More), RowLabelX(card), Base(y + sugH / 2, 12), _text, 12 * S, Fg3);
            y += sugH;
        }
        if (p.Status)
        {
            Text(Truncate(_state.AiModelsStatus, _text, 12 * S, card.Width - 70 * S), RowLabelX(card), Base(y + sugH / 2, 12), _text, 12 * S, Fg3);
            y += sugH;
        }
        return y;
    }

    /// <summary>A settings row whose value is edited inline (Enter saves, Esc cancels).</summary>
    private void EditRow(SKRect card, float y, string label, string value, string id, string placeholder, bool secret,
        string icon, SKColor tile)
    {
        var row = RowRect(card, y);
        IconTile(card.Left + 14 * S, row.MidY, icon, tile);
        Text(label, RowLabelX(card), Base(row.MidY, 14), _text, 14 * S, Fg);
        float labelEnd = RowLabelX(card) + Math.Max(56 * S, Measure(label, _text, 14 * S) + 14 * S);

        if (_state.FocusId == id)
        {
            var field = new SKRect(labelEnd, row.MidY - 14 * S, card.Right - 52 * S, row.MidY + 14 * S);
            RoundRect(field, 8 * S, White(0.09f));
            using (var ring = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1.2f * S, Color = Accent.WithAlpha(130) })
                _c.DrawRoundRect(field, 8 * S, 8 * S, ring);

            string raw = _state.FieldEdit.Text;
            string shown = secret ? MaskKey(raw) : raw;
            float size = 13 * S, inner = field.Width - 18 * S;
            int caret = Math.Clamp(shown.Length - (raw.Length - _state.FieldEdit.Caret), 0, shown.Length);
            // Show the part around the caret that fits.
            int start = 0;
            while (start < caret && Measure(shown[start..caret], _text, size) > inner) start++;
            string vis = shown[start..];
            while (vis.Length > 0 && Measure(vis, _text, size) > inner) vis = vis[..^1];
            float tx = field.Left + 9 * S;
            if (raw.Length == 0) Text(placeholder, tx, Base(row.MidY, 13), _text, size, Fg3);
            else Text(vis, tx, Base(row.MidY, 13), _text, size, Fg);
            if (((int)(_time * 2) & 1) == 0)
            {
                float cx = tx + Measure(shown[start..caret], _text, size);
                using var cp = new SKPaint { IsAntialias = true, Color = Accent, StrokeWidth = 2 * S };
                _c.DrawLine(cx, row.MidY - 8 * S, cx, row.MidY + 8 * S, cp);
            }
            RequestWake(0.5f - (float)(_time % 0.5));
            TextButton(Loc.T("ai.ok"), card.Right - 16 * S, row.MidY, _textSemi, Accent, SKTextAlign.Right, () => _act.CommitField());
            return;
        }

        string display = secret ? (value.Length > 0 ? "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022" : "") : value;
        float maxW = card.Right - 34 * S - labelEnd;
        if (display.Length > 0) Text(Truncate(display, _text, 13 * S, maxW), card.Right - 32 * S, Base(row.MidY, 13), _text, 13 * S, Fg2, SKTextAlign.Right);
        else Text(placeholder, card.Right - 32 * S, Base(row.MidY, 13), _text, 13 * S, Fg3, SKTextAlign.Right);
        Icon("\uE76C", card.Right - 18 * S, row.MidY, 10 * S, Fg3);
        AddRegion(SKRect.Inflate(row, -3 * S, -2 * S), () => _act.BeginEditField(id), radius: 10 * S);
    }

    /// <summary>API models matching what's typed in the model field (first 6).</summary>
    private (List<string> list, int more) ModelSuggestions()
    {
        var all = _state.AiModels;
        string q = _state.FieldEdit.Text.Trim();
        // A complete id that's already picked shows the whole list again.
        if (all.Contains(q)) q = "";
        var hits = all.Where(m => q.Length == 0 || m.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        const int max = 6;
        return (hits.Take(max).ToList(), Math.Max(0, hits.Count - max));
    }

    /// <summary>Bullets with the last 4 characters visible, so a pasted key can be checked.</summary>
    private static string MaskKey(string key) =>
        key.Length <= 4 ? new string('\u2022', key.Length) : new string('\u2022', Math.Min(24, key.Length - 4)) + key[^4..];
}
