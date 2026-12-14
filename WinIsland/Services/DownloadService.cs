using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace WinIsland.Services;

/// <summary>
/// Download progress for the island, from two sources:
/// <list type="bullet">
/// <item>The WinIsland browser extension (Chrome/Edge/Brave/Opera) posts the
/// exact bytes received / total of each download to a small HTTP endpoint on
/// 127.0.0.1 once a second.</item>
/// <item>Without the extension, the Downloads folder is watched for partial
/// files (.crdownload, .part, …). Their growing size gives the speed and the
/// amount received, but not the total.</item>
/// </list>
/// Windows doesn't expose a browser's download progress to other apps (the
/// taskbar progress is write-only), so these are the two reliable sources.
/// </summary>
public sealed class DownloadService
{
    public const int Port = 47613;
    private static readonly string[] PartialExts = { ".crdownload", ".part", ".partial", ".opdownload" };
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ExtensionTimeout = TimeSpan.FromSeconds(4);

    private readonly AppState _state;
    private readonly Action _notify;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    private sealed class Tracked
    {
        public DownloadItem Item = new();
        public long LastBytes;
        public DateTime LastSample;
        public DateTime LastWrite;
    }

    private readonly Dictionary<string, Tracked> _folder = new(StringComparer.OrdinalIgnoreCase);
    private DownloadItem[] _exact = Array.Empty<DownloadItem>();
    private DateTime _lastExtension = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _recentDone = new(StringComparer.OrdinalIgnoreCase);
    private string _dir = "";
    private FileSystemWatcher? _watcher;

    /// <summary>True when the extension has reported in during this session.</summary>
    public bool ExtensionSeen { get; private set; }

    public DownloadService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start()
    {
        _dir = DownloadsFolder();
        if (Directory.Exists(_dir))
        {
            try
            {
                _watcher = new FileSystemWatcher(_dir) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size };
                _watcher.Created += (_, _) => Wake();
                _watcher.Renamed += (_, _) => Wake();
                _watcher.Changed += (_, e) => { if (IsPartial(e.FullPath)) Wake(); };
                _watcher.EnableRaisingEvents = true;
            }
            catch { _watcher = null; }
        }
        _ = Task.Run(FolderLoopAsync);
        _ = Task.Run(ServerLoopAsync);
    }

    private void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    // =====================================================================
    // Folder watcher
    // =====================================================================

    private async Task FolderLoopAsync()
    {
        while (true)
        {
            bool active = false;
            try
            {
                lock (_lock)
                {
                    active = ScanFolder();
                    if (DateTime.UtcNow - _lastExtension > ExtensionTimeout) _exact = Array.Empty<DownloadItem>();
                    active |= _exact.Length > 0;
                }
                Publish();
            }
            catch { }
            if (active) await Task.Delay(800);
            else await _wake.WaitAsync(30000); // events wake us; the timeout is a safety net
        }
    }

    /// <summary>Updates the tracked partial files; returns true while any is still growing.</summary>
    private bool ScanFolder()
    {
        if (_dir.Length == 0 || !Directory.Exists(_dir)) return false;
        var now = DateTime.UtcNow;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ext in PartialExts)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(_dir, "*" + ext); }
            catch { continue; }
            foreach (var path in files)
            {
                seen.Add(path);
                FileInfo fi;
                try { fi = new FileInfo(path); fi.Refresh(); }
                catch { continue; }
                long len = fi.Exists ? fi.Length : 0;

                if (!_folder.TryGetValue(path, out var t))
                {
                    t = new Tracked
                    {
                        Item = new DownloadItem { Id = "f:" + path, Name = DisplayName(path) },
                        LastBytes = len, LastSample = now, LastWrite = fi.LastWriteTimeUtc,
                    };
                    _folder[path] = t;
                }
                double dt = (now - t.LastSample).TotalSeconds;
                if (dt > 0.2)
                {
                    double inst = Math.Max(0, (len - t.LastBytes) / dt);
                    t.Item.BytesPerSec = t.Item.BytesPerSec <= 0 ? inst : t.Item.BytesPerSec * 0.6 + inst * 0.4;
                    t.LastSample = now;
                }
                if (len != t.LastBytes) t.LastWrite = now;
                t.LastBytes = len;
                t.Item.Received = len;
            }
        }

        // Partial files that went away: renamed to the final name = finished.
        foreach (var path in _folder.Keys.ToList())
        {
            if (seen.Contains(path)) continue;
            var t = _folder[path];
            _folder.Remove(path);
            string final = StripPartial(path);
            bool wasActive = now - t.LastWrite < StaleAfter;
            if (wasActive && File.Exists(final) && !RecentlyDone(Path.GetFileName(final)))
                AnnounceDone(Path.GetFileName(final));
        }

        return _folder.Values.Any(t => now - t.LastWrite < StaleAfter);
    }

    private static bool IsPartial(string path) =>
        PartialExts.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private static string StripPartial(string path)
    {
        foreach (var e in PartialExts)
            if (path.EndsWith(e, StringComparison.OrdinalIgnoreCase)) return path[..^e.Length];
        return path;
    }

    private static string DisplayName(string path)
    {
        string name = Path.GetFileName(StripPartial(path));
        // Chromium names a download "Unconfirmed 123456" until it has the real name.
        if (name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Não confirmado", StringComparison.OrdinalIgnoreCase))
            return "Download";
        return name;
    }

    // =====================================================================
    // Publishing & alerts
    // =====================================================================

    private void Publish()
    {
        DownloadItem[] list;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var items = new List<DownloadItem>(_exact);
            bool extensionLive = _exact.Length > 0;
            foreach (var (path, t) in _folder)
            {
                if (now - t.LastWrite >= StaleAfter) continue; // leftover from an interrupted download
                // The extension already reports Chromium downloads exactly.
                if (extensionLive && path.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)) continue;
                if (items.Any(i => string.Equals(i.Name, t.Item.Name, StringComparison.OrdinalIgnoreCase))) continue;
                items.Add(t.Item);
            }
            list = items.ToArray();
        }

        var prev = _state.Downloads;
        _state.Downloads = list;
        if (list.Length > 0 || prev.Length > 0) _notify();
    }

    private bool RecentlyDone(string name)
    {
        var now = DateTime.UtcNow;
        foreach (var k in _recentDone.Where(kv => now - kv.Value > TimeSpan.FromSeconds(30)).Select(kv => kv.Key).ToList())
            _recentDone.Remove(k);
        return _recentDone.ContainsKey(name);
    }

    private void AnnounceDone(string name)
    {
        _recentDone[name] = DateTime.UtcNow;
        if (!_state.Settings.AlertDownload) return;
        _state.SetAlert(new AlertInfo
        {
            Icon = "\uE73E", // check mark
            Title = Loc.T("dl.done"),
            Subtitle = name,
            Accent = new SKColor(48, 209, 88),
        }, 4000);
        _notify();
    }

    // =====================================================================
    // Extension endpoint (127.0.0.1 only)
    // =====================================================================

    private async Task ServerLoopAsync()
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
        }
        catch { return; } // port taken: folder mode only

        while (true)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync();
                _ = Task.Run(() => HandleAsync(client));
            }
            catch { await Task.Delay(500); }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            client.ReceiveTimeout = 3000;
            using var stream = client.GetStream();
            using var cts = new CancellationTokenSource(3000);

            // Read headers (and any body bytes that came with them).
            var buf = new byte[64 * 1024];
            int len = 0, headerEnd = -1;
            while (headerEnd < 0 && len < buf.Length)
            {
                int n = await stream.ReadAsync(buf.AsMemory(len), cts.Token);
                if (n <= 0) return;
                len += n;
                headerEnd = IndexOf(buf, len, "\r\n\r\n"u8);
            }
            if (headerEnd < 0) return;

            string head = Encoding.ASCII.GetString(buf, 0, headerEnd);
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return;
            string method = parts[0], path = parts[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1))
            {
                int c = l.IndexOf(':');
                if (c > 0) headers[l[..c].Trim()] = l[(c + 1)..].Trim();
            }

            // Only our extension: a custom header (web pages can't send it to
            // another origin without a preflight we never approve) and, when the
            // browser sets one, an extension origin.
            bool fromExtension = headers.TryGetValue("X-WinIsland", out var marker) && marker == "1"
                && (!headers.TryGetValue("Origin", out var origin)
                    || origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                    || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase));
            if (method != "POST" || !fromExtension)
            {
                await WriteAsync(stream, "403 Forbidden", cts.Token);
                return;
            }

            int contentLength = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out int v) ? v : 0;
            if (contentLength < 0 || contentLength > buf.Length - headerEnd - 4) { await WriteAsync(stream, "413 Payload Too Large", cts.Token); return; }
            int bodyStart = headerEnd + 4;
            while (len - bodyStart < contentLength)
            {
                int n = await stream.ReadAsync(buf.AsMemory(len), cts.Token);
                if (n <= 0) return;
                len += n;
            }
            var body = new ReadOnlyMemory<byte>(buf, bodyStart, contentLength);

            if (path == "/downloads") OnProgress(body);
            else if (path == "/downloads/done") OnDone(body);
            else { await WriteAsync(stream, "404 Not Found", cts.Token); return; }
            await WriteAsync(stream, "204 No Content", cts.Token);
        }
        catch { }
    }

    private static int IndexOf(byte[] buf, int len, ReadOnlySpan<byte> needle) =>
        buf.AsSpan(0, len).IndexOf(needle);

    private static async Task WriteAsync(NetworkStream s, string status, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await s.WriteAsync(bytes, ct);
    }

    private sealed class ExtItem
    {
        public string? id { get; set; }
        public string? name { get; set; }
        public long received { get; set; }
        public long total { get; set; }
        public bool paused { get; set; }
    }

    private sealed class ExtBatch
    {
        public ExtItem[]? items { get; set; }
    }

    private void OnProgress(ReadOnlyMemory<byte> body)
    {
        var batch = JsonSerializer.Deserialize<ExtBatch>(body.Span);
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            var prev = _exact.ToDictionary(i => i.Id);
            var list = new List<DownloadItem>();
            foreach (var e in (batch?.items ?? Array.Empty<ExtItem>()).Take(20))
            {
                if (string.IsNullOrEmpty(e.id)) continue;
                string id = "x:" + e.id;
                var item = new DownloadItem
                {
                    Id = id,
                    Name = Truncate(string.IsNullOrWhiteSpace(e.name) ? "Download" : e.name!, 120),
                    Received = Math.Max(0, e.received),
                    Total = e.total > 0 ? e.total : -1,
                    Exact = true,
                };
                if (prev.TryGetValue(id, out var old))
                {
                    double dt = (now - _lastExtension).TotalSeconds;
                    double inst = dt > 0.2 ? Math.Max(0, (item.Received - old.Received) / dt) : old.BytesPerSec;
                    item.BytesPerSec = e.paused ? 0 : (old.BytesPerSec <= 0 ? inst : old.BytesPerSec * 0.6 + inst * 0.4);
                }
                list.Add(item);
            }
            _exact = list.ToArray();
            _lastExtension = now;
            ExtensionSeen = true;
            _state.DownloadExtension = true;
        }
        Wake();
        Publish();
    }

    private sealed class ExtDone
    {
        public string? name { get; set; }
    }

    private void OnDone(ReadOnlyMemory<byte> body)
    {
        var done = JsonSerializer.Deserialize<ExtDone>(body.Span);
        string name = Truncate(string.IsNullOrWhiteSpace(done?.name) ? "Download" : done!.name!, 120);
        lock (_lock)
        {
            if (RecentlyDone(name)) return;
            AnnounceDone(name);
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    // =====================================================================
    // Known folder
    // =====================================================================

    private static string DownloadsFolder()
    {
        try
        {
            var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr p) == 0)
            {
                try { return Marshal.PtrToStringUni(p) ?? ""; }
                finally { Marshal.FreeCoTaskMem(p); }
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
