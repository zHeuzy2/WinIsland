using SkiaSharp;

namespace WinIsland;

/// <summary>
/// Font fallback. Segoe UI has no Korean, Japanese or Chinese glyphs (nor
/// emoji), so text in those scripts drew as empty boxes. Strings the primary
/// typeface can't fully render are split into runs, each drawn with a font
/// that has its characters (Malgun Gothic, Yu Gothic, Microsoft YaHei,
/// Segoe UI Emoji...), picked by the system font manager.
/// </summary>
public sealed partial class Renderer
{
    /// <summary>
    /// Removes invisible formatting characters that Skia would draw as boxes:
    /// bidi isolates and marks (Discord wraps names in U+2068/U+2069), zero-width
    /// space, word joiner, BOM, soft hyphen. Zero-width (non-)joiners stay, since
    /// emoji sequences and some scripts need them; so do the tag characters of
    /// flag emoji (outside the BMP, never touched here).
    /// </summary>
    internal static string StripInvisible(string s)
    {
        int i = 0;
        for (; i < s.Length; i++) if (IsInvisible(s[i])) break;
        if (i == s.Length) return s; // common case: nothing to remove, no allocation
        var sb = new System.Text.StringBuilder(s.Length);
        sb.Append(s, 0, i);
        for (; i < s.Length; i++) if (!IsInvisible(s[i])) sb.Append(s[i]);
        return sb.ToString();
    }

    private static bool IsInvisible(char c) =>
        c > 0x7E && c != '\u200C' && c != '\u200D'
        && !char.IsSurrogate(c)
        && char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format;
    private readonly Dictionary<(SKTypeface, int, bool), SKTypeface> _fallbacks = new();
    private readonly Dictionary<(string, SKTypeface), List<(string, SKTypeface)>?> _runCache = new();

    /// <summary>Runs of (text, typeface), or null when the primary typeface covers the whole string.</summary>
    private List<(string text, SKTypeface face)>? Runs(string s, SKTypeface tf)
    {
        if (IsPlainAscii(s)) return null;
        var key = (s, tf);
        if (_runCache.TryGetValue(key, out var cached)) return cached;

        List<(string, SKTypeface)>? runs = null;
        if (!tf.ContainsGlyphs(s))
        {
            runs = new List<(string, SKTypeface)>();
            // Kana in the line means Japanese: its Han characters take the Japanese font too.
            bool japanese = s.Any(ch => ch is >= '\u3040' and <= '\u30FF');
            var sb = new System.Text.StringBuilder();
            SKTypeface? current = null;
            for (int i = 0; i < s.Length; i += char.IsSurrogatePair(s, i) ? 2 : 1)
            {
                int cp = char.ConvertToUtf32(s, i);
                int len = char.IsSurrogatePair(s, i) ? 2 : 1;
                // Spaces, joiners and variation selectors stay with the run they're in.
                bool neutral = cp is 0x20 or 0x200B or 0x200D or (>= 0xFE00 and <= 0xFE0F) || char.IsControl(s, i);
                SKTypeface face = neutral && current != null ? current
                    : tf.ContainsGlyph(cp) ? tf : Fallback(tf, cp, japanese);
                if (current != null && !ReferenceEquals(face, current))
                {
                    runs.Add((sb.ToString(), current));
                    sb.Clear();
                }
                current = face;
                sb.Append(s, i, len);
            }
            if (sb.Length > 0 && current != null) runs.Add((sb.ToString(), current));
            if (runs.Count == 1 && ReferenceEquals(runs[0].Item2, tf)) runs = null;
        }

        if (_runCache.Count > 2000) _runCache.Clear();
        _runCache[key] = runs;
        return runs;
    }

    private static bool IsPlainAscii(string s)
    {
        foreach (char c in s) if (c > 0x7E) return false;
        return true;
    }

    /// <summary>A system font with the character, matching the primary's weight; the primary itself if none.</summary>
    private SKTypeface Fallback(SKTypeface tf, int cp, bool japanese)
    {
        if (_fallbacks.TryGetValue((tf, cp, japanese), out var face)) return face;
        // Windows' UI fonts per script first (their bold weights match Segoe's
        // look); the system match covers everything else.
        face = null!;
        if (PreferredFamily(cp, japanese) is { } family
            && SKTypeface.FromFamilyName(family, tf.FontStyle) is { } pref
            && pref.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase) && pref.ContainsGlyph(cp))
            face = pref;
        face ??= SKFontManager.Default.MatchCharacter(tf.FamilyName, tf.FontStyle, PreferredLanguages(cp), cp) ?? tf;
        // The match can come back in another weight (e.g. Malgun Gothic regular for
        // bold text): ask its family for the primary's weight explicitly.
        if (!ReferenceEquals(face, tf) && face.FontWeight != tf.FontWeight)
        {
            var weighted = SKTypeface.FromFamilyName(face.FamilyName, tf.FontStyle);
            if (weighted != null && weighted.ContainsGlyph(cp)) face = weighted;
        }
        _fallbacks[(tf, cp, japanese)] = face;
        return face;
    }

    private static string? PreferredFamily(int cp, bool japanese) => cp switch
    {
        >= 0xAC00 and <= 0xD7AF or >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F => "Malgun Gothic",
        >= 0x3040 and <= 0x30FF => "Yu Gothic UI",
        _ when japanese && (cp is >= 0x3000 and <= 0x9FFF || cp is >= 0xFF00 and <= 0xFFEF) => "Yu Gothic UI",
        >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x3000 and <= 0x303F or >= 0xFF00 and <= 0xFFEF => "Microsoft YaHei UI",
        _ => null,
    };

    // Han characters are shared by Chinese and Japanese: hint the language so
    // kana-adjacent text gets a Japanese face and the rest a Chinese one.
    private static string[]? PreferredLanguages(int cp) => cp switch
    {
        >= 0x3040 and <= 0x30FF => new[] { "ja-JP" },
        >= 0xAC00 and <= 0xD7AF or >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F => new[] { "ko-KR" },
        _ => null,
    };
}
