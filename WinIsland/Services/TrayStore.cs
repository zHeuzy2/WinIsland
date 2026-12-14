using System.Text.Json;

namespace WinIsland.Services;

/// <summary>
/// The file tray: a short list of file references dropped on the island,
/// persisted to %AppData%\WinIsland\tray.json. Items are only touched on the
/// UI thread; thumbnails and existence checks run in the background and are
/// published through the items' volatile fields.
/// </summary>
public sealed class TrayStore
{
    public const int MaxItems = 40;

    private readonly Action _notify;
    private readonly List<TrayItem> _items = new();

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland", "tray.json");

    public TrayStore(Action notify, bool persist = true)
    {
        _notify = notify;
        _persist = persist;
        if (persist) Load();
        _ = Task.Run(CheckLoopAsync);
    }

    private readonly bool _persist;

    /// <summary>Snapshot for drawing (UI thread).</summary>
    public IReadOnlyList<TrayItem> Items => _items;

    /// <summary>Adds paths (newest first), skipping ones already on the tray. Returns how many were added.</summary>
    public int Add(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (var raw in paths)
        {
            string path = raw.Trim();
            if (path.Length == 0 || _items.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
            var item = new TrayItem { Path = path, AddedUtc = DateTime.UtcNow };
            _items.Insert(0, item);
            Refresh(item);
            added++;
        }
        while (_items.Count > MaxItems) _items.RemoveAt(_items.Count - 1);
        if (added > 0) Save();
        return added;
    }

    public void Remove(TrayItem item)
    {
        if (_items.Remove(item)) Save();
    }

    public void Clear()
    {
        _items.Clear();
        Save();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var list = JsonSerializer.Deserialize<List<TrayItem>>(File.ReadAllText(FilePath));
            if (list == null) return;
            foreach (var i in list.Where(i => !string.IsNullOrWhiteSpace(i.Path)).Take(MaxItems))
            {
                _items.Add(i);
                Refresh(i);
            }
        }
        catch { /* a broken file just means an empty tray */ }
    }

    private void Save()
    {
        if (!_persist) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_items));
        }
        catch { }
    }

    /// <summary>Checks the file and loads its thumbnail in the background.</summary>
    private void Refresh(TrayItem item)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                item.IsFolder = Directory.Exists(item.Path);
                item.Missing = !item.IsFolder && !File.Exists(item.Path);
                if (!item.Missing) item.Thumb ??= await ShellIcon.FromPathAsync(item.Path, 96);
            }
            catch { }
            _notify();
        });
    }

    /// <summary>Files can be moved or deleted while on the tray: re-check now and then.</summary>
    private async Task CheckLoopAsync()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            TrayItem[] snapshot;
            try { snapshot = _items.ToArray(); } catch { continue; } // list mutated mid-copy: next round
            bool changed = false;
            foreach (var item in snapshot)
            {
                try
                {
                    bool missing = !Directory.Exists(item.Path) && !File.Exists(item.Path);
                    if (missing != item.Missing) { item.Missing = missing; changed = true; }
                    if (!missing && item.Thumb == null) { item.Thumb = await ShellIcon.FromPathAsync(item.Path, 96); changed = true; }
                }
                catch { }
            }
            if (changed) _notify();
        }
    }
}
