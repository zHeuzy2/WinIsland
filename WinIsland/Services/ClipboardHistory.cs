using System.Runtime.InteropServices;
using System.Text.Json;
using static WinIsland.Native;

namespace WinIsland.Services;

public sealed class ClipEntry
{
    public string Text { get; set; } = "";
    public DateTime CopiedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// Recent text clipboard entries, newest first. Lives on the UI thread: the
/// window receives WM_CLIPBOARDUPDATE and calls <see cref="CaptureFromClipboard"/>.
/// Content flagged by password managers is never recorded, and nothing touches
/// the disk unless the user turns on persistence.
/// </summary>
public sealed class ClipboardHistory
{
    public const int MaxEntries = 30;
    private const int MaxChars = 20000;

    private readonly List<ClipEntry> _items = new();
    public IReadOnlyList<ClipEntry> Items => _items;

    private bool _persist;

    // Formats set by password managers / sensitive sources to opt out of
    // clipboard history and monitoring tools.
    private static readonly uint FmtExclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint FmtViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");
    private static readonly uint FmtCanInclude = RegisterClipboardFormat("CanIncludeInClipboardHistory");

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland", "clipboard.json");

    /// <summary>Applies the persistence preference; turning it off deletes the file.</summary>
    public void SetPersist(bool persist)
    {
        _persist = persist;
        if (persist)
        {
            if (_items.Count == 0) Load();
            else Save();
        }
        else
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
        }
    }

    /// <summary>Reads the current clipboard text and records it. Returns true when the list changed.</summary>
    public bool CaptureFromClipboard(IntPtr hwnd)
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return false;
        if (FmtExclude != 0 && IsClipboardFormatAvailable(FmtExclude)) return false;
        if (FmtViewerIgnore != 0 && IsClipboardFormatAvailable(FmtViewerIgnore)) return false;

        string? text = null;
        // Another process may still hold the clipboard right after it changes.
        for (int attempt = 0; attempt < 3 && text == null; attempt++)
        {
            if (!OpenClipboard(hwnd)) { Thread.Sleep(15); continue; }
            try
            {
                if (FmtCanInclude != 0 && IsClipboardFormatAvailable(FmtCanInclude))
                {
                    // DWORD 0 means "don't keep this in history".
                    IntPtr hv = GetClipboardData(FmtCanInclude);
                    IntPtr pv = hv == IntPtr.Zero ? IntPtr.Zero : GlobalLock(hv);
                    if (pv != IntPtr.Zero)
                    {
                        try { if (Marshal.ReadInt32(pv) == 0) return false; }
                        finally { GlobalUnlock(hv); }
                    }
                }

                IntPtr h = GetClipboardData(CF_UNICODETEXT);
                if (h == IntPtr.Zero) return false;
                IntPtr p = GlobalLock(h);
                if (p == IntPtr.Zero) return false;
                try { text = Marshal.PtrToStringUni(p) ?? ""; }
                finally { GlobalUnlock(h); }
            }
            finally { CloseClipboard(); }
        }

        return text != null && Add(text);
    }

    public bool Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length > MaxChars) text = text[..MaxChars];

        int existing = _items.FindIndex(e => e.Text == text);
        if (existing == 0) return false;
        if (existing > 0) _items.RemoveAt(existing);

        _items.Insert(0, new ClipEntry { Text = text, CopiedAt = DateTime.Now });
        while (_items.Count > MaxEntries) _items.RemoveAt(_items.Count - 1);
        if (_persist) Save();
        return true;
    }

    public void Remove(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        _items.RemoveAt(index);
        if (_persist) Save();
    }

    public void Clear()
    {
        _items.Clear();
        if (_persist) Save();
    }

    /// <summary>Puts <paramref name="text"/> back on the system clipboard.</summary>
    public static bool WriteToClipboard(IntPtr hwnd, string text)
    {
        if (!OpenClipboard(hwnd)) return false;
        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hMem == IntPtr.Zero) return false;
            IntPtr p = GlobalLock(hMem);
            if (p == IntPtr.Zero) { GlobalFree(hMem); return false; }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, p, text.Length);
                Marshal.WriteInt16(p, text.Length * 2, 0);
            }
            finally { GlobalUnlock(hMem); }
            // On success the system owns the memory; free it only on failure.
            if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero) { GlobalFree(hMem); return false; }
            return true;
        }
        finally { CloseClipboard(); }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var list = JsonSerializer.Deserialize<List<ClipEntry>>(File.ReadAllText(FilePath));
            if (list == null) return;
            _items.Clear();
            _items.AddRange(list.Take(MaxEntries));
        }
        catch { /* corrupt file: start empty */ }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_items));
        }
        catch { /* non-fatal */ }
    }
}
