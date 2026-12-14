using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace WinIsland.Services;

public sealed class NotifEntry
{
    public string App { get; set; } = "";
    public string Aumid { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTime At { get; set; } = DateTime.Now;
}

/// <summary>
/// Notifications the island showed, newest first. Written by the notification
/// listener (thread pool) and the UI thread, read by the render thread through
/// <see cref="Items"/>, an immutable snapshot replaced on every change. With
/// persistence on, the list is saved encrypted for the Windows user (DPAPI);
/// turning it off deletes the file.
/// </summary>
public sealed class NotificationHistory
{
    public const int MaxEntries = 60;
    private const int MaxChars = 600;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WinIsland.notifications.v1");

    private readonly Action _notify;
    private readonly bool _canPersist;
    private readonly object _lock = new();
    private List<NotifEntry> _items = new();
    private volatile NotifEntry[] _snapshot = Array.Empty<NotifEntry>();
    private bool _persist;

    // App icons by AUMID (or name), shared with the live alert. null = no icon (monogram).
    private readonly ConcurrentDictionary<string, SKImage?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _loading = new(StringComparer.OrdinalIgnoreCase);

    public NotificationHistory(Action notify, bool canPersist = true)
    {
        _notify = notify;
        _canPersist = canPersist;
    }

    public NotifEntry[] Items => _snapshot;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland", "notifications.bin");

    /// <summary>Applies the persistence preference; turning it off deletes the file.</summary>
    public void SetPersist(bool persist)
    {
        if (!_canPersist) return;
        lock (_lock)
        {
            _persist = persist;
            if (persist)
            {
                if (_items.Count == 0) LoadLocked();
                else SaveLocked();
            }
            else
            {
                try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
            }
        }
        _notify();
    }

    public void Add(string app, string aumid, string title, string body)
    {
        var e = new NotifEntry
        {
            App = Clip(app), Aumid = aumid.Trim(), Title = Clip(title), Body = Clip(body), At = DateTime.Now,
        };
        lock (_lock)
        {
            _items.Insert(0, e);
            if (_items.Count > MaxEntries) _items.RemoveRange(MaxEntries, _items.Count - MaxEntries);
            PublishLocked();
        }
        _notify();
    }

    public void Remove(NotifEntry entry)
    {
        lock (_lock)
        {
            if (!_items.Remove(entry)) return;
            PublishLocked();
        }
        _notify();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            PublishLocked();
        }
        _notify();
    }

    // ---- icons ----

    public static string IconKey(string aumid, string app) => aumid.Length > 0 ? aumid : app;

    /// <summary>Stores an icon the listener already resolved.</summary>
    public void PutIcon(string key, SKImage? icon) { if (key.Length > 0) _icons[key] = icon; }

    public bool TryGetIcon(string key, out SKImage? icon) => _icons.TryGetValue(key, out icon);

    /// <summary>The entry's app icon; loads it in the background (repainting when ready) if needed.</summary>
    public SKImage? Icon(NotifEntry e)
    {
        string key = IconKey(e.Aumid, e.App);
        if (_icons.TryGetValue(key, out var img)) return img ?? NotificationService.Monogram(e.App);
        if (e.Aumid.Length > 0 && _loading.TryAdd(key, true))
        {
            _ = Task.Run(async () =>
            {
                var loaded = await ShellIcon.FromAumidAsync(e.Aumid, 64);
                _icons[key] = loaded;
                _notify();
            });
        }
        return NotificationService.Monogram(e.App);
    }

    // ---- storage ----

    private void PublishLocked()
    {
        _snapshot = _items.ToArray();
        if (_persist) SaveLocked();
    }

    private void LoadLocked()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var json = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
            var list = JsonSerializer.Deserialize<List<NotifEntry>>(json);
            if (list == null) return;
            _items = list.Take(MaxEntries).ToList();
            _snapshot = _items.ToArray();
        }
        catch { /* corrupt or from another user: start empty */ }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var json = JsonSerializer.SerializeToUtf8Bytes(_items);
            File.WriteAllBytes(FilePath, ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser));
        }
        catch { /* non-fatal */ }
    }

    private static string Clip(string s) => s.Length > MaxChars ? s[..MaxChars] : s;
}
