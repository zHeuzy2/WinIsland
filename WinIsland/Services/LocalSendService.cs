using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace WinIsland.Services;

/// <summary>
/// LocalSend (https://localsend.org, protocol v2) on the local network: finds
/// phones running the LocalSend app, sends them files, and receives files from
/// them after the user accepts on the island. Nothing leaves the LAN.
/// <list type="bullet">
/// <item>Discovery: UDP multicast 224.0.0.167:53317 announcements, plus the
/// /register HTTP call phones make back to us.</item>
/// <item>Sending: POST prepare-upload (the phone asks its user), then one
/// POST upload per file with the raw bytes.</item>
/// <item>Receiving: our own HTTP server on TCP 53317 answers register /
/// prepare-upload / upload / cancel; files land in Downloads.</item>
/// </list>
/// </summary>
public sealed class LocalSendService
{
    public const int Port = 53317;
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.167");
    private static readonly TimeSpan DeviceTtl = TimeSpan.FromMinutes(30);

    private readonly AppState _state;
    private readonly Action _notify;
    private readonly string _fingerprint;
    private readonly string _alias;
    private readonly ConcurrentDictionary<string, LsDevice> _devices = new();
    private readonly HttpClient _http;
    private UdpClient? _udp;
    private bool _serverUp;

    /// <summary>Called on the UI thread side when files were received (paths), so they can go to the tray.</summary>
    public event Action<List<string>, string>? Received;

    public LocalSendService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
        _alias = "WinIsland · " + Environment.MachineName;
        _clientCert = LoadOrCreateCertificate();
        // With a client certificate, LocalSend rejects (403) any request whose
        // info.fingerprint isn't the SHA-256 of that certificate, uppercase hex.
        _fingerprint = Convert.ToHexString(SHA256.HashData(_clientCert.RawData));
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                // LocalSend's HTTPS server requires a client certificate (TLS alert
                // 116 "certificate required" otherwise): present a self-signed one.
                ClientCertificates = new X509CertificateCollection { _clientCert },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => _clientCert,
                // Devices use self-signed certificates; trust is the announced
                // fingerprint (SHA-256 of the certificate), checked below.
                RemoteCertificateValidationCallback = (_, cert, _, _) => CheckCertificate(cert),
            },
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private readonly X509Certificate2 _clientCert;

    private static string CertPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland", "localsend.cert");

    /// <summary>
    /// This PC's LocalSend identity: a self-signed certificate kept across runs
    /// (so phones recognize it, e.g. as a favorite). Stored encrypted for the
    /// current Windows user (DPAPI).
    /// </summary>
    private static X509Certificate2 LoadOrCreateCertificate()
    {
        try
        {
            if (File.Exists(CertPath))
            {
                var pfx = ProtectedData.Unprotect(File.ReadAllBytes(CertPath), null, DataProtectionScope.CurrentUser);
                var cert = new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable);
                if (cert.HasPrivateKey && cert.NotAfter > DateTime.Now.AddDays(30)) return cert;
            }
        }
        catch (Exception ex) { ErrorLog.Write("LocalSend cert load", ex); }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=WinIsland", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var tmp = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        byte[] bytes = tmp.Export(X509ContentType.Pfx);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CertPath)!);
            File.WriteAllBytes(CertPath, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) { ErrorLog.Write("LocalSend cert save", ex); }
        // Re-import so Schannel gets a key it can use (ephemeral keys don't work for TLS).
        return new X509Certificate2(bytes, (string?)null, X509KeyStorageFlags.Exportable);
    }

    private object Info(bool announce) => new
    {
        alias = _alias,
        version = "2.1",
        deviceModel = "Windows",
        deviceType = "desktop",
        fingerprint = _fingerprint,
        port = Port,
        protocol = "http",
        download = false,
        announce,
    };

    private object RegisterInfo() => new
    {
        alias = _alias, version = "2.1", deviceModel = "Windows", deviceType = "desktop",
        fingerprint = _fingerprint, port = Port, protocol = "http", download = false,
    };

    public void Start()
    {
        _ = Task.Run(ServerLoopAsync);
        _ = Task.Run(MulticastLoopAsync);
    }

    /// <summary>Asks LocalSend devices on the network to (re)introduce themselves.</summary>
    public void Refresh() => _ = Task.Run(AnnounceAsync);

    // =====================================================================
    // Discovery
    // =====================================================================

    private async Task MulticastLoopAsync()
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
            foreach (var local in LocalIPv4())
                try { udp.JoinMulticastGroup(Group, local); } catch { }
            udp.MulticastLoopback = false;
            _udp = udp;
        }
        catch (Exception ex) { ErrorLog.Write("LocalSend multicast bind", ex); return; }

        await AnnounceAsync();
        _ = Task.Run(async () =>
        {
            // Phones only announce when their app opens; re-announcing now and
            // then lets a phone that just opened LocalSend find us quickly too.
            while (true) { await Task.Delay(TimeSpan.FromSeconds(45)); await AnnounceAsync(); Prune(); }
        });

        while (true)
        {
            try
            {
                var res = await _udp.ReceiveAsync();
                var node = JsonNode.Parse(res.Buffer);
                if (node == null) continue;
                var dev = ParseDevice(node, res.RemoteEndPoint.Address.ToString());
                if (dev == null) continue;
                AddDevice(dev);
                bool announce = node["announce"]?.GetValue<bool>() ?? node["announcement"]?.GetValue<bool>() ?? false;
                if (announce) _ = Task.Run(() => RespondAsync(dev));
            }
            catch (ObjectDisposedException) { return; }
            catch { }
        }
    }

    private async Task AnnounceAsync()
    {
        var udp = _udp;
        if (udp == null) return;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(Info(announce: true));
            await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(Group, Port));
        }
        catch { }
    }

    /// <summary>Answers an announcement: HTTP register first, multicast as the fallback.</summary>
    private async Task RespondAsync(LsDevice dev)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var resp = await _http.PostAsync(Url(dev, "register"), JsonContent(RegisterInfo()), cts.Token);
            if (resp.IsSuccessStatusCode) return;
        }
        catch { }
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(Info(announce: false));
            if (_udp != null) await _udp.SendAsync(bytes, bytes.Length, new IPEndPoint(Group, Port));
        }
        catch { }
    }

    private LsDevice? ParseDevice(JsonNode node, string ip)
    {
        string fp = node["fingerprint"]?.GetValue<string>() ?? "";
        if (fp.Length == 0 || fp == _fingerprint) return null; // ourselves
        string alias = node["alias"]?.GetValue<string>() ?? "LocalSend";
        int port = node["port"]?.GetValue<int>() ?? Port;
        string protocol = node["protocol"]?.GetValue<string>() ?? "https";
        return new LsDevice(fp, Clip(alias, 40), ip, port, protocol == "http" ? "http" : "https",
            node["deviceType"]?.GetValue<string>(), node["deviceModel"]?.GetValue<string>());
    }

    private void AddDevice(LsDevice dev)
    {
        _devices[dev.Fingerprint] = dev;
        Publish();
    }

    private void Prune()
    {
        foreach (var kv in _devices)
            if (DateTime.UtcNow - kv.Value.LastSeenUtc > DeviceTtl) _devices.TryRemove(kv.Key, out _);
        Publish();
    }

    private void Publish()
    {
        _state.Phones = _devices.Values.OrderByDescending(d => d.IsMobile).ThenBy(d => d.Alias).ToArray();
        _notify();
    }

    private static IEnumerable<IPAddress> LocalIPv4()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (!ni.SupportsMulticast) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork) yield return ua.Address;
        }
    }

    // ---- certificate pinning ----

    private bool CheckCertificate(X509Certificate? cert)
    {
        if (cert == null) return false;
        try
        {
            // LocalSend's fingerprint is the SHA-256 of the certificate (DER): the
            // phone must present the certificate it announced.
            string hash = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
            if (_devices.Keys.Any(fp => Norm(fp) == hash)) return true;
            ErrorLog.Write("LocalSend cert", new Exception("unknown certificate " + hash[..16]));
            return false;
        }
        catch { return false; }
    }

    private static string Norm(string fp) => fp.Replace(":", "").Trim().ToUpperInvariant();

    // =====================================================================
    // Sending
    // =====================================================================

    private static string Url(LsDevice d, string route, string query = "") =>
        $"{d.Protocol}://{d.Ip}:{d.Port}/api/localsend/v2/{route}{query}";

    private static StringContent JsonContent(object o) =>
        new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private CancellationTokenSource? _sendCts;

    public void CancelSend() => _sendCts?.Cancel();

    /// <summary>Sends files (folders are sent with their contents) to a device; progress shows on the island.</summary>
    public async Task SendAsync(LsDevice dev, IReadOnlyList<string> paths)
    {
        var files = Expand(paths);
        if (files.Count == 0) return;
        var cts = _sendCts = new CancellationTokenSource();
        long total = files.Sum(f => f.size);
        string title = files.Count == 1 ? files[0].name : string.Format(Loc.T("ls.nfiles"), files.Count);
        var item = new DownloadItem
        {
            Id = "ls:send", Name = title + " → " + dev.Alias, Total = total, Upload = true,
            Status = Loc.T("ls.waiting"),
        };
        SetTransfer(item);

        try
        {
            // 1) Metadata: the phone shows its accept dialog; this waits for the answer.
            var meta = new Dictionary<string, object?>();
            foreach (var f in files)
                meta[f.id] = new { id = f.id, fileName = f.name, size = f.size, fileType = Mime(f.name), sha256 = (string?)null, preview = (string?)null };
            using var prep = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(prep.Token, cts.Token);
            using var resp = await _http.PostAsync(Url(dev, "prepare-upload"),
                JsonContent(new { info = RegisterInfo(), files = meta }), linked.Token);

            if (resp.StatusCode == HttpStatusCode.NoContent) { Done(item, dev, ok: true); return; }
            if (!resp.IsSuccessStatusCode)
            {
                string why = await resp.Content.ReadAsStringAsync(CancellationToken.None);
                ErrorLog.Write($"LocalSend prepare-upload to {dev.Alias} ({dev.Ip})", new Exception($"{(int)resp.StatusCode}: {why}"));
            }
            if (resp.StatusCode is HttpStatusCode.Forbidden) { Fail(item, Loc.T("ls.rejected")); return; }
            if (resp.StatusCode is HttpStatusCode.Unauthorized) { Fail(item, Loc.T("ls.pin")); return; }
            if (resp.StatusCode is HttpStatusCode.Conflict) { Fail(item, Loc.T("ls.busy")); return; }
            resp.EnsureSuccessStatusCode();

            var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            string session = body?["sessionId"]?.GetValue<string>() ?? "";
            var tokens = body?["files"]?.AsObject();
            if (session.Length == 0 || tokens == null) { Fail(item, Loc.T("ls.failed")); return; }

            // 2) The bytes, one file at a time, with live progress.
            item.Status = null;
            long sentBefore = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var f in files)
            {
                if (!tokens.TryGetPropertyValue(f.id, out var tok) || tok == null) { sentBefore += f.size; continue; } // skipped by the phone
                string q = $"?sessionId={Uri.EscapeDataString(session)}&fileId={Uri.EscapeDataString(f.id)}&token={Uri.EscapeDataString(tok.GetValue<string>())}";
                await using var fs = new FileStream(f.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, useAsync: true);
                long baseSent = sentBefore;
                var content = new StreamContent(new ProgressStream(fs, n =>
                {
                    item.Received = baseSent + n;
                    double s = sw.Elapsed.TotalSeconds;
                    if (s > 0.3) item.BytesPerSec = item.Received / s;
                    _notify();
                }), 1 << 16);
                content.Headers.ContentLength = f.size;
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                using var up = await _http.PostAsync(Url(dev, "upload", q), content, cts.Token);
                up.EnsureSuccessStatusCode();
                sentBefore += f.size;
            }
            Done(item, dev, ok: true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Fail(item, Loc.T("ls.cancelled"));
        }
        catch (OperationCanceledException)
        {
            Fail(item, Loc.T("ls.noanswer"));
        }
        catch (Exception ex)
        {
            ErrorLog.Write("LocalSend send to " + dev.Alias + " (" + dev.Ip + ")", ex);
            Fail(item, Loc.T("ls.failed"));
        }
        finally
        {
            if (ReferenceEquals(_sendCts, cts)) _sendCts = null;
        }
    }

    private static List<(string id, string path, string name, long size)> Expand(IReadOnlyList<string> paths)
    {
        var list = new List<(string, string, string, long)>();
        foreach (var p in paths)
        {
            try
            {
                if (File.Exists(p))
                    list.Add((Guid.NewGuid().ToString("N"), p, Path.GetFileName(p), new FileInfo(p).Length));
                else if (Directory.Exists(p))
                {
                    // Folders keep their structure: "Folder/sub/file.txt".
                    string root = Path.GetDirectoryName(Path.GetFullPath(p).TrimEnd('\\')) ?? "";
                    foreach (var f in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Take(2000))
                        list.Add((Guid.NewGuid().ToString("N"), f, Path.GetRelativePath(root, f).Replace('\\', '/'), new FileInfo(f).Length));
                }
            }
            catch { }
        }
        return list;
    }

    private void SetTransfer(DownloadItem item)
    {
        _state.Transfers = _state.Transfers.Where(t => t.Id != item.Id).Append(item).ToArray();
        _notify();
    }

    private void ClearTransfer(DownloadItem item)
    {
        _state.Transfers = _state.Transfers.Where(t => !ReferenceEquals(t, item)).ToArray();
        _notify();
    }

    private void Done(DownloadItem item, LsDevice dev, bool ok)
    {
        ClearTransfer(item);
        _state.SetAlert(new AlertInfo
        {
            Icon = "\uE73E",
            Title = string.Format(Loc.T("ls.sent"), dev.Alias),
            Subtitle = item.Name.Split(" → ")[0],
            Accent = new SKColor(48, 209, 88),
        }, 4000);
        _notify();
    }

    private void Fail(DownloadItem item, string why)
    {
        ClearTransfer(item);
        _state.SetAlert(new AlertInfo { Icon = "\uE783", Title = why, Subtitle = item.Name, Accent = new SKColor(255, 69, 58) }, 4500);
        _notify();
    }

    private static string Mime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp",
        ".heic" => "image/heic", ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska",
        ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".wav" => "audio/wav", ".flac" => "audio/flac",
        ".pdf" => "application/pdf", ".zip" => "application/zip", ".apk" => "application/vnd.android.package-archive",
        ".txt" => "text/plain", ".doc" or ".docx" => "application/msword", ".xls" or ".xlsx" => "application/vnd.ms-excel",
        _ => "application/octet-stream",
    };

    // =====================================================================
    // HTTP server (register + receiving)
    // =====================================================================

    private sealed class Session
    {
        public string Id = Guid.NewGuid().ToString("N");
        public string Ip = "";
        public string From = "";
        public Dictionary<string, (string token, string name, long size)> Files = new();
        public List<string> Saved = new();
        public DownloadItem Item = new();
        public long Done;
        public int Remaining;
        public long LastActivityTicks = DateTime.UtcNow.Ticks;
    }

    private volatile Session? _session;

    private async Task ServerLoopAsync()
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, Port);
            listener.Start();
            _serverUp = true;
        }
        catch (Exception ex)
        {
            // The LocalSend desktop app (or something else) owns the port: send-only mode.
            ErrorLog.Write("LocalSend server bind", ex);
            return;
        }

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

    public bool ServerRunning => _serverUp;

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            if (!IsLan(remote)) return; // LAN peers only
            string ip = remote.ToString();
            var stream = client.GetStream();

            var req = await HttpRequest.ReadHeadAsync(stream);
            if (req == null) return;
            string route = req.Path;
            var q = req.Query;

            switch (route)
            {
                case "/api/localsend/v2/info" when req.Method == "GET":
                case "/api/localsend/v1/info" when req.Method == "GET":
                    await req.RespondJsonAsync(200, RegisterInfo());
                    return;

                case "/api/localsend/v2/register" when req.Method == "POST":
                {
                    var node = JsonNode.Parse(await req.ReadBodyAsync(64 * 1024));
                    if (node != null && ParseDevice(node, ip) is { } dev) AddDevice(dev);
                    await req.RespondJsonAsync(200, RegisterInfo());
                    return;
                }

                case "/api/localsend/v2/prepare-upload" when req.Method == "POST":
                    await PrepareUploadAsync(req, ip);
                    return;

                case "/api/localsend/v2/upload" when req.Method == "POST":
                    await UploadAsync(req, ip, q);
                    return;

                case "/api/localsend/v2/cancel" when req.Method == "POST":
                {
                    var s = _session;
                    if (s != null && s.Ip == ip && q.GetValueOrDefault("sessionId") == s.Id) EndSession(s, cancelled: true);
                    await req.RespondAsync(200);
                    return;
                }

                default:
                    await req.RespondAsync(404);
                    return;
            }
        }
        catch (Exception ex) { ErrorLog.Write("LocalSend request", ex); }
    }

    private static bool IsLan(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        var b = a.GetAddressBytes();
        if (b.Length != 4) return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    private async Task PrepareUploadAsync(HttpRequest req, string ip)
    {
        if (_session != null || _state.Incoming != null) { await req.RespondAsync(409); return; }
        var node = JsonNode.Parse(await req.ReadBodyAsync(4 * 1024 * 1024));
        var info = node?["info"];
        var files = node?["files"]?.AsObject();
        if (info == null || files == null || files.Count == 0) { await req.RespondAsync(400); return; }

        string from = Clip(info["alias"]?.GetValue<string>() ?? ip, 40);
        if (ParseDevice(info, ip) is { } dev) AddDevice(dev);

        var s = new Session { Ip = ip, From = from };
        foreach (var (key, f) in files)
        {
            if (f == null) continue;
            string name = SafeName(f["fileName"]?.GetValue<string>() ?? key);
            long size = f["size"]?.GetValue<long>() ?? 0;
            s.Files[key] = (Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), name, size);
            if (s.Files.Count >= 1000) break;
        }

        // Ask on the island; no answer within a minute counts as a decline.
        var ask = new IncomingRequest
        {
            From = from, FileCount = s.Files.Count, TotalBytes = s.Files.Values.Sum(f => f.size),
            FirstName = s.Files.Values.First().name,
            Names = s.Files.Values.Select(f => Path.GetFileName(f.name)).Take(3).ToList(),
        };
        _state.Incoming = ask;
        _notify();
        var answered = await Task.WhenAny(ask.Answer.Task, Task.Delay(TimeSpan.FromSeconds(IncomingRequest.TimeoutSec)));
        bool ok = answered == ask.Answer.Task && ask.Answer.Task.Result;
        if (ReferenceEquals(_state.Incoming, ask)) _state.Incoming = null;
        _notify();
        if (!ok) { await req.RespondAsync(403); return; }

        s.Remaining = s.Files.Count;
        s.Item = new DownloadItem
        {
            Id = "ls:recv", Name = (s.Files.Count == 1 ? s.Files.Values.First().name : string.Format(Loc.T("ls.nfiles"), s.Files.Count)) + " ← " + from,
            Total = ask.TotalBytes, Upload = false,
        };
        _session = s;
        SetTransfer(s.Item);
        _ = Task.Run(async () =>
        {
            // A phone that stops sending (app closed, Wi-Fi lost) shouldn't block
            // every later transfer: end the session after a minute of silence.
            while (ReferenceEquals(_session, s))
            {
                await Task.Delay(10000);
                if (DateTime.UtcNow.Ticks - Interlocked.Read(ref s.LastActivityTicks) > TimeSpan.FromSeconds(60).Ticks)
                    EndSession(s, cancelled: s.Saved.Count == 0);
            }
        });
        await req.RespondJsonAsync(200, new { sessionId = s.Id, files = s.Files.ToDictionary(kv => kv.Key, kv => kv.Value.token) });
    }

    private async Task UploadAsync(HttpRequest req, string ip, Dictionary<string, string> q)
    {
        var s = _session;
        string fileId = q.GetValueOrDefault("fileId") ?? "";
        if (s == null || q.GetValueOrDefault("sessionId") != s.Id || s.Ip != ip
            || !s.Files.TryGetValue(fileId, out var f) || q.GetValueOrDefault("token") != f.token)
        {
            await req.RespondAsync(403);
            return;
        }

        string target = UniquePath(Path.Combine(ReceiveFolder(), f.name));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using (var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                await req.CopyBodyToAsync(fs, n =>
                {
                    Interlocked.Exchange(ref s.LastActivityTicks, DateTime.UtcNow.Ticks);
                    Interlocked.Add(ref s.Done, n);
                    s.Item.Received = Interlocked.Read(ref s.Done);
                    double secs = sw.Elapsed.TotalSeconds;
                    if (secs > 0.3) s.Item.BytesPerSec = s.Item.Received / Math.Max(0.3, secs);
                    _notify();
                });
            }
            lock (s) s.Saved.Add(target);
            await req.RespondAsync(200);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("LocalSend receive", ex);
            try { File.Delete(target); } catch { }
            await req.RespondAsync(500);
        }
        if (Interlocked.Decrement(ref s.Remaining) == 0) EndSession(s, cancelled: false);
    }

    private void EndSession(Session s, bool cancelled)
    {
        if (!ReferenceEquals(_session, s)) return;
        _session = null;
        ClearTransfer(s.Item);
        List<string> saved;
        lock (s) saved = s.Saved.ToList();
        if (saved.Count > 0) Received?.Invoke(saved, s.From);
        _state.SetAlert(new AlertInfo
        {
            Icon = cancelled ? "\uE783" : "\uE73E",
            Title = cancelled ? Loc.T("ls.cancelled") : string.Format(Loc.T("ls.received"), s.From),
            Subtitle = saved.Count == 1 ? Path.GetFileName(saved[0]) : string.Format(Loc.T("ls.nfiles"), saved.Count),
            Accent = cancelled ? new SKColor(142, 142, 147) : new SKColor(48, 209, 88),
        }, 4500);
        _notify();
    }

    private static string ReceiveFolder()
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Path.Combine(downloads, "LocalSend");
    }

    /// <summary>File name from a phone, made safe: no absolute paths, no "..", no invalid characters.</summary>
    private static string SafeName(string name)
    {
        var parts = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != "." && p != "..")
            .Select(p => new string(p.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.'))
            .Where(p => p.Length > 0).Take(8).ToArray();
        return parts.Length == 0 ? "arquivo" : Path.Combine(parts);
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            string p = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
        return Path.Combine(dir, $"{stem} {Guid.NewGuid():N}{ext}");
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>Reads through a stream, reporting the running byte count.</summary>
internal sealed class ProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly Action<long> _progress;
    private long _total;
    private long _lastReport;

    public ProgressStream(Stream inner, Action<long> progress) { _inner = inner; _progress = progress; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        int n = await _inner.ReadAsync(buffer, ct);
        Report(n);
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = _inner.Read(buffer, offset, count);
        Report(n);
        return n;
    }

    private void Report(int n)
    {
        _total += n;
        if (n == 0 || _total - _lastReport > 256 * 1024) { _lastReport = _total; _progress(_total); }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _total; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Minimal HTTP/1.1 request handling over a raw socket (one request per connection).</summary>
internal sealed class HttpRequest
{
    public string Method = "", Path = "";
    public Dictionary<string, string> Query = new();
    public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
    private Stream _s = null!;
    private byte[] _pre = Array.Empty<byte>(); // body bytes read along with the headers
    private int _preOff;

    public static async Task<HttpRequest?> ReadHeadAsync(Stream s)
    {
        var buf = new byte[16 * 1024];
        int len = 0, end = -1;
        using var cts = new CancellationTokenSource(10000);
        while (end < 0)
        {
            if (len == buf.Length) return null;
            int n = await s.ReadAsync(buf.AsMemory(len), cts.Token);
            if (n <= 0) return null;
            len += n;
            end = buf.AsSpan(0, len).IndexOf("\r\n\r\n"u8);
        }
        var lines = Encoding.ASCII.GetString(buf, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var r = new HttpRequest { Method = first[0], _s = s };
        string target = first[1];
        int qi = target.IndexOf('?');
        r.Path = qi >= 0 ? target[..qi] : target;
        if (qi >= 0)
            foreach (var kv in target[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = kv.IndexOf('=');
                if (eq > 0) r.Query[Uri.UnescapeDataString(kv[..eq])] = Uri.UnescapeDataString(kv[(eq + 1)..]);
            }
        foreach (var l in lines.Skip(1))
        {
            int c = l.IndexOf(':');
            if (c > 0) r.Headers[l[..c].Trim()] = l[(c + 1)..].Trim();
        }
        r._pre = buf[(end + 4)..len];
        return r;
    }

    private long ContentLength => Headers.TryGetValue("Content-Length", out var v) && long.TryParse(v, out long n) ? n : -1;

    public async Task<byte[]> ReadBodyAsync(int max)
    {
        long len = ContentLength;
        if (len < 0 || len > max) throw new InvalidDataException("body too large");
        var ms = new MemoryStream();
        await CopyBodyToAsync(ms, null);
        return ms.ToArray();
    }

    /// <summary>Copies the body (Content-Length or chunked) to <paramref name="dst"/>.</summary>
    public async Task CopyBodyToAsync(Stream dst, Action<long>? progress)
    {
        long len = ContentLength;
        bool chunked = Headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        var buf = new byte[1 << 16];
        long pending = 0;
        void Count(long n) { pending += n; if (pending >= 256 * 1024) { progress?.Invoke(pending); pending = 0; } }

        if (!chunked)
        {
            long left = len < 0 ? 0 : len;
            int fromPre = (int)Math.Min(left, _pre.Length - _preOff);
            if (fromPre > 0) { await dst.WriteAsync(_pre.AsMemory(_preOff, fromPre)); _preOff += fromPre; left -= fromPre; Count(fromPre); }
            while (left > 0)
            {
                using var cts = new CancellationTokenSource(30000);
                int n = await _s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), cts.Token);
                if (n <= 0) throw new EndOfStreamException();
                await dst.WriteAsync(buf.AsMemory(0, n));
                left -= n;
                Count(n);
            }
        }
        else
        {
            while (true)
            {
                string sizeLine = await ReadLineAsync();
                int semi = sizeLine.IndexOf(';');
                long size = Convert.ToInt64((semi >= 0 ? sizeLine[..semi] : sizeLine).Trim(), 16);
                if (size == 0) { await ReadLineAsync(); break; }
                long left = size;
                while (left > 0)
                {
                    int n = await ReadSomeAsync(buf, (int)Math.Min(buf.Length, left));
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    left -= n;
                    Count(n);
                }
                await ReadLineAsync();
            }
        }
        if (pending > 0) progress?.Invoke(pending);
    }

    private async Task<int> ReadSomeAsync(byte[] buf, int max)
    {
        if (_preOff < _pre.Length)
        {
            int n = Math.Min(max, _pre.Length - _preOff);
            Array.Copy(_pre, _preOff, buf, 0, n);
            _preOff += n;
            return n;
        }
        using var cts = new CancellationTokenSource(30000);
        int r = await _s.ReadAsync(buf.AsMemory(0, max), cts.Token);
        if (r <= 0) throw new EndOfStreamException();
        return r;
    }

    private async Task<string> ReadLineAsync()
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            int n = await ReadSomeAsync(one, 1);
            if (n <= 0) break;
            if (one[0] == '\n') break;
            if (one[0] != '\r') sb.Append((char)one[0]);
            if (sb.Length > 256) throw new InvalidDataException("bad chunk");
        }
        return sb.ToString();
    }

    public Task RespondAsync(int code) => WriteAsync(code, null, null);

    public Task RespondJsonAsync(int code, object body) =>
        WriteAsync(code, JsonSerializer.SerializeToUtf8Bytes(body), "application/json");

    private async Task WriteAsync(int code, byte[]? body, string? type)
    {
        string reason = code switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 409 => "Conflict", _ => "Error" };
        var head = new StringBuilder($"HTTP/1.1 {code} {reason}\r\nConnection: close\r\nContent-Length: {body?.Length ?? 0}\r\n");
        if (type != null) head.Append("Content-Type: ").Append(type).Append("\r\n");
        head.Append("\r\n");
        await _s.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        if (body != null) await _s.WriteAsync(body);
        await _s.FlushAsync();
    }
}
