using System.Text;

namespace WinIsland;

/// <summary>
/// An editable text buffer with a caret, fed by the low-level keyboard hook
/// while it has focus (the island never takes real keyboard focus). Used by
/// the assistant prompt and the inline settings fields. UI thread only.
/// </summary>
public sealed class TextField
{
    private readonly StringBuilder _text = new();
    private readonly int _max;
    private readonly bool _multiline;

    public int Caret;

    public TextField(int maxLength, bool multiline)
    {
        _max = maxLength;
        _multiline = multiline;
    }

    public string Text => _text.ToString();
    public int Length => _text.Length;

    public void Set(string s)
    {
        _text.Clear();
        Caret = 0;
        Insert(s);
    }

    public void Clear() { _text.Clear(); Caret = 0; }

    public void Insert(string s)
    {
        if (string.IsNullOrEmpty(s)) return;
        s = s.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ');
        if (!_multiline) s = s.Replace('\n', ' ');
        if (_text.Length + s.Length > _max) s = s[..Math.Max(0, _max - _text.Length)];
        if (s.Length == 0) return;
        _text.Insert(Caret, s);
        Caret += s.Length;
    }

    public void Backspace(bool word = false)
    {
        if (Caret <= 0) return;
        int from = word ? WordStart(Caret) : Caret - 1;
        if (!word && from > 0 && char.IsLowSurrogate(_text[from])) from--;
        _text.Remove(from, Caret - from);
        Caret = from;
    }

    public void DeleteForward()
    {
        if (Caret >= _text.Length) return;
        int n = Caret + 1 < _text.Length && char.IsHighSurrogate(_text[Caret]) ? 2 : 1;
        _text.Remove(Caret, n);
    }

    public void MoveCaret(int delta)
    {
        int c = Math.Clamp(Caret + delta, 0, _text.Length);
        // Never land between the halves of a surrogate pair (emoji).
        if (c > 0 && c < _text.Length && char.IsLowSurrogate(_text[c])) c += delta < 0 ? -1 : 1;
        Caret = Math.Clamp(c, 0, _text.Length);
    }

    public void Home() => Caret = 0;
    public void End() => Caret = _text.Length;

    private int WordStart(int from)
    {
        int i = from;
        while (i > 0 && char.IsWhiteSpace(_text[i - 1])) i--;
        while (i > 0 && !char.IsWhiteSpace(_text[i - 1])) i--;
        return i;
    }
}
