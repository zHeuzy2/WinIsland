using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Location.Nearby.Connections;
using SkiaSharp;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;
using SFrame = Sharing.Nearby.Frame;
using SV1 = Sharing.Nearby.V1Frame;

namespace WinIsland.QuickShare;

/// <summary>
/// Quick Share (Google's Nearby Share, also what Samsung phones use) over the
/// local Wi-Fi: this PC shows up in the Android share sheet and receives
/// files after the user accepts on the island, and it can send files to
/// Android phones whose Quick Share visibility is "Everyone".
/// <list type="bullet">
/// <item>Receiving: we advertise _FC9F5ED42C8A._tcp over mDNS and run the
/// server side of the protocol.</item>
/// <item>Sending: a BLE advertisement wakes nearby phones up, they answer
/// over mDNS, and we connect to them as the client.</item>
/// </list>
/// </summary>
public sealed class QuickShareService
{
    private const string ServiceType = "_FC9F5ED42C8A._tcp.local";
    private static readonly TimeSpan DeviceTtl = TimeSpan.FromMinutes(2);

    private readonly AppState _state;
    private readonly Action _notify;
    private readonly string _endpointId = RandomEndpointId();
    private readonly string _deviceName = Environment.MachineName;
    private byte[]? _endpointInfo; // generated once: Android ties it to our endpoint ID
    private Mdns? _mdns;
    private TcpListener? _listener;
    private readonly Dictionary<string, (LsDevice dev, DateTime seen)> _devices = new();
    private readonly object _lock = new();

    /// <summary>Files received (paths) and who sent them, for the tray.</summary>
    public event Action<List<string>, string>? Received;

    public QuickShareService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }
        catch (Exception ex) { ErrorLog.Write("QuickShare listen", ex); _listener = null; }

        try
        {
            _mdns = new Mdns(ServiceType);
            _mdns.Found += OnFound;
            _mdns.Start();
            if (_listener != null) AdvertiseSelf();
        }
        catch (Exception ex) { ErrorLog.Write("QuickShare mDNS", ex); }

        // Network changes (new Wi-Fi, new address): announce ourselves again.
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            try { if (_listener != null) AdvertiseSelf(); } catch { }
        };
        StartBleWatcher();
    }

    // ---- Android's "someone nearby is sharing" BLE beacon ----

    private BluetoothLEAdvertisementWatcher? _watcher;
    private long _lastAnnounceTicks;

    /// <summary>
    /// An Android phone that opens the share sheet broadcasts a BLE beacon with
    /// service data for 0xFE2C. Android sometimes misses an mDNS service that
    /// was already up before it started looking, so on each beacon we re-announce
    /// (at most every 2 s). This is what makes the PC show up every time.
    /// </summary>
    private void StartBleWatcher()
    {
        try
        {
            _watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
            _watcher.Received += (sender, e) =>
            {
                try
                {
                    bool quickShare = false;
                    foreach (var s in e.Advertisement.DataSections)
                    {
                        if (s.DataType != 0x16 || s.Data.Length < 2) continue;
                        var r = DataReader.FromBuffer(s.Data);
                        byte lo = r.ReadByte(), hi = r.ReadByte();
                        if (lo == 0x2C && hi == 0xFE) { quickShare = true; break; }
                    }
                    if (!quickShare || _listener == null || _mdns == null) return;
                    long now = DateTime.UtcNow.Ticks;
                    if (now - Interlocked.Read(ref _lastAnnounceTicks) < TimeSpan.FromSeconds(2).Ticks) return;
                    Interlocked.Exchange(ref _lastAnnounceTicks, now);
                    Trace($"ble: Quick Share beacon from {e.BluetoothAddress:X12}, re-announcing");
                    _ = _mdns.AnnounceAsync();
                }
                catch { }
            };
            _watcher.Start();
        }
        catch (Exception ex) { ErrorLog.Write("QuickShare BLE watcher", ex); }
    }

    private void AdvertiseSelf()
    {
        // Service name: 0x23, 4-char endpoint ID, 3 bytes of SHA256("NearbySharing"), 2 zero bytes.
        var name = new byte[10];
        name[0] = 0x23;
        Encoding.ASCII.GetBytes(_endpointId).CopyTo(name, 1);
        name[5] = 0xFC; name[6] = 0x9F; name[7] = 0x5E;
        var txt = new Dictionary<string, string> { ["n"] = Base64Url(_endpointInfo ??= EndpointInfo(_deviceName)) };
        int port = ((IPEndPoint)_listener!.LocalEndpoint).Port;
        _mdns!.Advertise(new Mdns.Instance(Base64Url(name), _deviceName + ".local", port, Mdns.PrimaryIPv4(), txt));
    }

    /// <summary>
    /// 1 byte: version(3) | visibility(1, 0 = visible) | device type(3) | reserved(1),
    /// 16 random bytes, then the name prefixed with its length.
    /// </summary>
    private static byte[] EndpointInfo(string name)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length > 255) nameBytes = nameBytes[..255];
        var b = new List<byte> { 3 << 1 }; // laptop
        b.AddRange(RandomNumberGenerator.GetBytes(16));
        b.Add((byte)nameBytes.Length);
        b.AddRange(nameBytes);
        return b.ToArray();
    }

    private static (string? name, int type) ParseEndpointInfo(byte[] d)
    {
        if (d.Length < 17) return (null, 0);
        int type = (d[0] >> 1) & 7;
        bool hidden = (d[0] & 0x10) != 0;
        if (hidden || d.Length < 18) return (null, type);
        int len = d[17];
        if (d.Length < 18 + len) return (null, type);
        return (Encoding.UTF8.GetString(d, 18, len), type);
    }

    private static string RandomEndpointId()
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        return new string(Enumerable.Range(0, 4).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? FromBase64Url(string s)
    {
        try
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
        catch { return null; }
    }

    private static void Trace(string message) => ErrorLog.Info("QuickShare", message);

    // =====================================================================
    // Discovery (sending side)
    // =====================================================================

    private BluetoothLEAdvertisementPublisher? _ble;
    private CancellationTokenSource? _discoverCts;

    /// <summary>
    /// Looks for phones for a few seconds: a BLE advertisement asks nearby
    /// Android devices to start advertising over mDNS, and we query mDNS.
    /// </summary>
    public void Discover(int seconds = 15)
    {
        _discoverCts?.Cancel();
        var cts = _discoverCts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        StartBle();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    if (_mdns != null) await _mdns.QueryAsync();
                    await Task.Delay(1500, cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (ReferenceEquals(_discoverCts, cts)) StopBle();
                Prune();
            }
        });
    }

    private void StartBle()
    {
        try
        {
            if (_ble != null) return;
            // Service data for UUID 0xFE2C: fc 12 8e 01 42, nine zeros, ten random bytes.
            var data = new List<byte> { 0x2C, 0xFE, 0xFC, 0x12, 0x8E, 0x01, 0x42 };
            data.AddRange(new byte[9]);
            data.AddRange(RandomNumberGenerator.GetBytes(10));
            var writer = new DataWriter();
            writer.WriteBytes(data.ToArray());
            var ad = new BluetoothLEAdvertisement();
            ad.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, writer.DetachBuffer()));
            _ble = new BluetoothLEAdvertisementPublisher(ad);
            _ble.StatusChanged += (_, e) =>
            {
                Trace("ble: wake-up advertising " + e.Status + (e.Error != Windows.Devices.Bluetooth.BluetoothError.Success ? " (" + e.Error + ")" : ""));
                if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted)
                    ErrorLog.Write("QuickShare BLE", new Exception("advertising aborted: " + e.Error));
            };
            _ble.Start();
        }
        catch (Exception ex) { ErrorLog.Write("QuickShare BLE start", ex); _ble = null; }
    }

    private void StopBle()
    {
        try { _ble?.Stop(); } catch { }
        _ble = null;
    }

    private void OnFound(Mdns.Instance inst)
    {
        var nameBytes = FromBase64Url(inst.Name);
        if (nameBytes == null || nameBytes.Length < 10 || nameBytes[0] != 0x23) return;
        if (nameBytes[5] != 0xFC || nameBytes[6] != 0x9F || nameBytes[7] != 0x5E) return;
        string endpointId = Encoding.ASCII.GetString(nameBytes, 1, 4);
        if (endpointId == _endpointId) return; // ourselves
        if (!inst.Txt.TryGetValue("n", out var n) || FromBase64Url(n) is not { } info) return;
        var (name, type) = ParseEndpointInfo(info);
        if (inst.Address == null) return;
        // Many Samsung/newer Android phones advertise "hidden" (no name in the
        // endpoint info, just 17 bytes) even with visibility set to Everyone:
        // fall back to the mDNS host name, like rquickshare does.
        if (name == null)
        {
            string host = inst.Host.Split('.')[0].Replace('-', ' ').Trim();
            name = host.Length > 0 && !host.StartsWith("Android", StringComparison.OrdinalIgnoreCase) ? host : "Android";
            if (type == 0) type = 1;
        }
        var dev = new LsDevice("qs:" + endpointId, name, inst.Address.ToString(), inst.Port, "qs",
            type is 1 or 2 or 5 ? "mobile" : "desktop", null);
        lock (_lock)
        {
            if (!_devices.ContainsKey(dev.Fingerprint)) Trace($"found {name} @{inst.Address}:{inst.Port} (type {type}, {info.Length}-byte endpoint info)");
            _devices[dev.Fingerprint] = (dev, DateTime.UtcNow);
        }
        Publish();
    }

    private void Prune()
    {
        lock (_lock)
            foreach (var k in _devices.Where(kv => DateTime.UtcNow - kv.Value.seen > DeviceTtl).Select(kv => kv.Key).ToList())
                _devices.Remove(k);
        Publish();
    }

    private void Publish()
    {
        lock (_lock) _state.QsDevices = _devices.Values.Select(v => v.dev).OrderBy(d => d.Alias).ToArray();
        _notify();
    }

    // =====================================================================
    // Sending (we are the client)
    // =====================================================================

    private CancellationTokenSource? _sendCts;
    public void CancelSend() => _sendCts?.Cancel();

    public async Task SendAsync(LsDevice dev, IReadOnlyList<string> paths)
    {
        var files = paths.Where(File.Exists).Select(p => (path: p, name: Path.GetFileName(p), size: new FileInfo(p).Length,
            id: RandomNumberGenerator.GetInt32(int.MaxValue) * 65536L + RandomNumberGenerator.GetInt32(65536))).ToList();
        if (files.Count == 0) return;
        var cts = _sendCts = new CancellationTokenSource();
        long total = files.Sum(f => f.size);
        string title = files.Count == 1 ? files[0].name : string.Format(Loc.T("ls.nfiles"), files.Count);
        var item = new DownloadItem { Id = "qs:send", Name = title + " â†’ " + dev.Alias, Total = total, Upload = true, Status = Loc.T("qs.connecting") };
        SetTransfer(item);

        using var tcp = new TcpClient();
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(8));
                await tcp.ConnectAsync(IPAddress.Parse(dev.Ip), dev.Port, connect.Token);
            }
            using var conn = new QsConnection(tcp, isServer: false);
            var ct = cts.Token;

            // Plaintext: who we are, then the key exchange.
            var request = new OfflineFrame
            {
                Version = OfflineFrame.Types.Version.V1,
                V1 = new V1Frame
                {
                    Type = V1Frame.Types.FrameType.ConnectionRequest,
                    ConnectionRequest = new ConnectionRequestFrame
                    {
                        EndpointId = _endpointId,
                        EndpointName = _deviceName,
                        EndpointInfo = ByteString.CopyFrom(_endpointInfo ??= EndpointInfo(_deviceName)),
                    },
                },
            };
            request.V1.ConnectionRequest.Mediums.Add(ConnectionRequestFrame.Types.Medium.WifiLan);
            await conn.WriteFrameAsync(request.ToByteArray(), ct);
            await conn.WriteFrameAsync(conn.BuildClientInit(), ct);

            var serverInit = await WithTimeout(conn.ReadFrameAsync, 15, ct);
            await conn.WriteFrameAsync(conn.ProcessServerInit(serverInit), ct);
            await conn.SendOfflineAsync(QsConnection.ConnectionResponse(), ct);

            var resp = OfflineFrame.Parser.ParseFrom(await WithTimeout(conn.ReadFrameAsync, 15, ct));
            if (resp.V1?.ConnectionResponse?.Response != ConnectionResponseFrame.Types.ResponseStatus.Accept)
            {
                Fail(item, Loc.T("ls.rejected"));
                return;
            }
            conn.EnableEncryption();
            item.Status = string.Format(Loc.T("qs.waitpin"), conn.Pin);
            _notify();

            await conn.SendSharingAsync(PairedKeyEncryption(), ct);
            using var keepAlive = KeepAliveLoop(conn, ct);

            bool sentIntro = false;
            while (true)
            {
                var frame = await conn.ReadOfflineAsync(ct);
                var v1 = frame.V1;
                if (v1 == null) continue;
                if (v1.Type == V1Frame.Types.FrameType.KeepAlive) { if (!v1.KeepAlive.Ack) await conn.SendKeepAliveAsync(true); continue; }
                if (v1.Type == V1Frame.Types.FrameType.Disconnection) { Fail(item, Loc.T("qs.closed")); return; }
                if (v1.Type != V1Frame.Types.FrameType.PayloadTransfer) continue;
                var sf = conn.TakeBytesPayload(v1.PayloadTransfer, out _);
                if (sf?.V1 == null) continue;

                switch (sf.V1.Type)
                {
                    case SV1.Types.FrameType.PairedKeyEncryption:
                        await conn.SendSharingAsync(PairedKeyResult(), ct);
                        break;
                    case SV1.Types.FrameType.PairedKeyResult when !sentIntro:
                        sentIntro = true;
                        await conn.SendSharingAsync(Introduction(files.Select(f => (f.name, f.size, f.id)).ToList()), ct);
                        break;
                    case SV1.Types.FrameType.Response:
                        var status = sf.V1.ConnectionResponse?.Status;
                        if (status != Sharing.Nearby.ConnectionResponseFrame.Types.Status.Accept)
                        {
                            Fail(item, status == Sharing.Nearby.ConnectionResponseFrame.Types.Status.NotEnoughSpace ? Loc.T("qs.nospace") : Loc.T("ls.rejected"));
                            await conn.SendDisconnectionAsync();
                            return;
                        }
                        item.Status = null;
                        await SendFilesAsync(conn, files, item, ct);
                        await conn.SendDisconnectionAsync();
                        await Task.Delay(500, CancellationToken.None); // let the phone read the last frames
                        Done(item, string.Format(Loc.T("ls.sent"), dev.Alias), title);
                        return;
                    case SV1.Types.FrameType.Cancel:
                        Fail(item, Loc.T("ls.cancelled"));
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { Fail(item, Loc.T("ls.cancelled")); }
        catch (Exception ex)
        {
            ErrorLog.Write($"QuickShare send to {dev.Alias} ({dev.Ip}:{dev.Port})", ex);
            Fail(item, Loc.T("ls.failed"));
        }
        finally { if (ReferenceEquals(_sendCts, cts)) _sendCts = null; }
    }

    private async Task SendFilesAsync(QsConnection conn, List<(string path, string name, long size, long id)> files, DownloadItem item, CancellationToken ct)
    {
        var buf = new byte[512 * 1024];
        long sent = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var f in files)
        {
            await using var fs = new FileStream(f.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, useAsync: true);
            long offset = 0;
            while (offset < f.size)
            {
                int n = await fs.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, f.size - offset)), ct);
                if (n <= 0) throw new EndOfStreamException();
                await conn.SendFileChunkAsync(f.id, f.size, offset, buf.AsMemory(0, n), last: false, ct);
                offset += n;
                sent += n;
                item.Received = sent;
                if (sw.Elapsed.TotalSeconds > 0.3) item.BytesPerSec = sent / sw.Elapsed.TotalSeconds;
                _notify();
            }
            await conn.SendFileChunkAsync(f.id, f.size, offset, ReadOnlyMemory<byte>.Empty, last: true, ct);
        }
    }

    private static async Task<byte[]> WithTimeout(Func<CancellationToken, Task<byte[]>> read, int seconds, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(seconds));
        return await read(t.Token);
    }

    /// <summary>Android drops connections that don't send keep-alives every ~10 s.</summary>
    private static IDisposable KeepAliveLoop(QsConnection conn, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(async () =>
        {
            try { while (true) { await Task.Delay(TimeSpan.FromSeconds(10), cts.Token); await conn.SendKeepAliveAsync(false); } }
            catch { }
        });
        return cts;
    }

    // ---- sharing frames ----

    private static SFrame PairedKeyEncryption() => new()
    {
        Version = SFrame.Types.Version.V1,
        V1 = new SV1
        {
            Type = SV1.Types.FrameType.PairedKeyEncryption,
            PairedKeyEncryption = new Sharing.Nearby.PairedKeyEncryptionFrame
            {
                // Account-bound identity we don't have; random values are accepted.
                SecretIdHash = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(6)),
                SignedData = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(72)),
            },
        },
    };

    private static SFrame PairedKeyResult() => new()
    {
        Version = SFrame.Types.Version.V1,
        V1 = new SV1
        {
            Type = SV1.Types.FrameType.PairedKeyResult,
            PairedKeyResult = new Sharing.Nearby.PairedKeyResultFrame { Status = Sharing.Nearby.PairedKeyResultFrame.Types.Status.Unable },
        },
    };

    private static SFrame Introduction(List<(string name, long size, long id)> files)
    {
        var intro = new Sharing.Nearby.IntroductionFrame();
        foreach (var (name, size, id) in files)
        {
            string mime = MimeOf(name);
            intro.FileMetadata.Add(new Sharing.Nearby.FileMetadata
            {
                Name = Sanitize(name), Size = size, PayloadId = id, Id = id, MimeType = mime,
                Type = mime.StartsWith("image/") ? Sharing.Nearby.FileMetadata.Types.Type.Image
                    : mime.StartsWith("video/") ? Sharing.Nearby.FileMetadata.Types.Type.Video
                    : mime.StartsWith("audio/") ? Sharing.Nearby.FileMetadata.Types.Type.Audio
                    : name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ? Sharing.Nearby.FileMetadata.Types.Type.AndroidApp
                    : Sharing.Nearby.FileMetadata.Types.Type.Unknown,
            });
        }
        return new SFrame { Version = SFrame.Types.Version.V1, V1 = new SV1 { Type = SV1.Types.FrameType.Introduction, Introduction = intro } };
    }

    private static SFrame Response(Sharing.Nearby.ConnectionResponseFrame.Types.Status status) => new()
    {
        Version = SFrame.Types.Version.V1,
        V1 = new SV1 { Type = SV1.Types.FrameType.Response, ConnectionResponse = new Sharing.Nearby.ConnectionResponseFrame { Status = status } },
    };

    private static string Sanitize(string name) =>
        new string(name.Select(c => "/\\?%*:|\"<>=".Contains(c) ? '_' : c).ToArray());

    private static string MimeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", ".heic" => "image/heic",
        ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", ".webm" => "video/webm",
        ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".wav" => "audio/wav", ".flac" => "audio/flac", ".ogg" => "audio/ogg",
        ".pdf" => "application/pdf", ".zip" => "application/zip", ".apk" => "application/vnd.android.package-archive",
        ".txt" => "text/plain", ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => "application/octet-stream",
    };

    // =====================================================================
    // Receiving (we are the server)
    // =====================================================================

    private async Task AcceptLoopAsync()
    {
        while (_listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync();
                var ip = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                Trace("accept: connection from " + ip);
                if (!IsLan(ip)) { client.Close(); continue; }
                _ = Task.Run(() => ServeAsync(client));
            }
            catch (ObjectDisposedException) { return; }
            catch { await Task.Delay(300); }
        }
    }

    private static bool IsLan(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        var b = a.GetAddressBytes();
        if (b.Length != 4) return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    private sealed class Incoming
    {
        public long Id;
        public string Name = "";
        public long Size;
        public string Path = "";
        public FileStream? Stream;
        public long Done;
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var conn = new QsConnection(client, isServer: true);
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;
        var files = new Dictionary<long, Incoming>();
        long textPayload = 0;
        Sharing.Nearby.TextMetadata? text = null;
        DownloadItem? item = null;
        string from = "Android";
        bool completed = false;
        IncomingRequest? pendingAsk = null;
        try
        {
            // ConnectionRequest -> ClientInit -> (ServerInit) -> ClientFinish -> ConnectionResponse
            var req = OfflineFrame.Parser.ParseFrom(await WithTimeout(conn.ReadFrameAsync, 15, ct));
            if (req.V1?.ConnectionRequest == null) { Trace("recv: first frame is not a connection request: " + req.V1?.Type); return; }
            var (name, _) = ParseEndpointInfo(req.V1.ConnectionRequest.EndpointInfo.ToByteArray());
            from = name ?? req.V1.ConnectionRequest.EndpointName ?? "Android";
            Trace($"recv: connection request from {from} (endpoint {req.V1.ConnectionRequest.EndpointId}, mediums {string.Join(",", req.V1.ConnectionRequest.Mediums)})");

            await conn.WriteFrameAsync(conn.ProcessClientInit(await WithTimeout(conn.ReadFrameAsync, 15, ct)), ct);
            conn.ProcessClientFinish(await WithTimeout(conn.ReadFrameAsync, 15, ct));
            var theirResponse = OfflineFrame.Parser.ParseFrom(await WithTimeout(conn.ReadFrameAsync, 15, ct));
            if (theirResponse.V1?.Type != V1Frame.Types.FrameType.ConnectionResponse) { Trace("recv: expected connection response, got " + theirResponse.V1?.Type); return; }
            Trace("recv: UKEY2 done, PIN " + conn.Pin);

            await conn.WriteFrameAsync(QsConnection.ConnectionResponse().ToByteArray(), ct);
            conn.EnableEncryption();
            await conn.SendSharingAsync(PairedKeyEncryption(), ct);
            using var keepAlive = KeepAliveLoop(conn, ct);

            while (true)
            {
                var frame = await conn.ReadOfflineAsync(ct);
                var v1 = frame.V1;
                if (v1 == null) continue;
                if (v1.Type != V1Frame.Types.FrameType.PayloadTransfer || v1.PayloadTransfer.PayloadHeader?.Type != PayloadTransferFrame.Types.PayloadHeader.Types.PayloadType.File)
                    Trace("recv: frame " + v1.Type);
                if (v1.Type == V1Frame.Types.FrameType.KeepAlive) { if (!v1.KeepAlive.Ack) await conn.SendKeepAliveAsync(true); continue; }
                if (v1.Type == V1Frame.Types.FrameType.Disconnection) break;
                if (v1.Type != V1Frame.Types.FrameType.PayloadTransfer) continue;
                var pt = v1.PayloadTransfer;

                if (pt.PayloadHeader?.Type == PayloadTransferFrame.Types.PayloadHeader.Types.PayloadType.File)
                {
                    if (!files.TryGetValue(pt.PayloadHeader.Id, out var f) || f.Stream == null) throw new InvalidDataException("unknown file payload");
                    if (pt.PayloadChunk.Offset != f.Done) throw new InvalidDataException("bad file offset");
                    var body = pt.PayloadChunk.Body;
                    if (f.Done + body.Length > f.Size) throw new InvalidDataException("file larger than announced");
                    if (body.Length > 0)
                    {
                        await f.Stream.WriteAsync(body.Memory, ct);
                        f.Done += body.Length;
                        if (item != null) { item.Received = files.Values.Sum(x => x.Done); _notify(); }
                    }
                    if ((pt.PayloadChunk.Flags & 1) != 0)
                    {
                        await f.Stream.DisposeAsync();
                        f.Stream = null;
                        if (files.Values.All(x => x.Stream == null)) { completed = true; break; }
                    }
                    continue;
                }

                var sf = conn.TakeBytesPayload(pt, out var raw);
                if (raw != null && pt.PayloadHeader.Id == textPayload && text != null)
                {
                    HandleText(text, Encoding.UTF8.GetString(raw), from);
                    completed = true;
                    break;
                }
                if (sf?.V1 == null) continue;
                Trace("recv: sharing frame " + sf.V1.Type);

                switch (sf.V1.Type)
                {
                    case SV1.Types.FrameType.PairedKeyEncryption:
                        await conn.SendSharingAsync(PairedKeyResult(), ct);
                        break;
                    case SV1.Types.FrameType.Introduction:
                    {
                        var intro = sf.V1.Introduction;
                        Trace($"recv: introduction, {intro.FileMetadata.Count} file(s), {intro.TextMetadata.Count} text(s), {intro.WifiCredentialsMetadata.Count} wifi, {intro.AppMetadata.Count} app(s)");
                        if (intro.FileMetadata.Count == 0 && intro.TextMetadata.Count == 1)
                        {
                            text = intro.TextMetadata[0];
                            textPayload = text.PayloadId;
                        }
                        else if (intro.FileMetadata.Count == 0)
                        {
                            await conn.SendSharingAsync(Response(Sharing.Nearby.ConnectionResponseFrame.Types.Status.UnsupportedAttachmentType), ct);
                            return;
                        }
                        foreach (var m in intro.FileMetadata.Take(1000))
                            files[m.PayloadId] = new Incoming { Id = m.PayloadId, Name = SafeName(m.Name), Size = m.Size };

                        var ask = new IncomingRequest
                        {
                            From = from, Via = "Quick Share", Pin = conn.Pin,
                            FileCount = Math.Max(1, files.Count),
                            TotalBytes = files.Count > 0 ? files.Values.Sum(f => f.Size) : text?.Size ?? 0,
                            FirstName = files.Count > 0 ? files.Values.First().Name : (text?.TextTitle ?? Loc.T("qs.text")),
                            Names = files.Count > 0 ? files.Values.Select(f => f.Name).Take(3).ToList() : new List<string>(),
                        };
                        if (_state.Incoming != null) { Trace("recv: another request is already waiting"); await conn.SendSharingAsync(Response(Sharing.Nearby.ConnectionResponseFrame.Types.Status.Reject), ct); return; }
                        _state.Incoming = ask;
                        pendingAsk = ask;
                        _notify();

                        // Wait for the user without blocking this loop: the phone keeps
                        // sending keep-alives while it waits and drops the connection if
                        // they go unanswered.
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var answered = await Task.WhenAny(ask.Answer.Task, Task.Delay(TimeSpan.FromSeconds(IncomingRequest.TimeoutSec), ct));
                                bool ok = answered == ask.Answer.Task && ask.Answer.Task.Result;
                                Trace("recv: user answered " + (ok ? "accept" : "decline/timeout"));
                                if (ReferenceEquals(_state.Incoming, ask)) _state.Incoming = null;
                                _notify();
                                if (!ok)
                                {
                                    await conn.SendSharingAsync(Response(Sharing.Nearby.ConnectionResponseFrame.Types.Status.Reject), ct);
                                    await conn.SendDisconnectionAsync();
                                    try { cts.Cancel(); } catch { }
                                    return;
                                }

                                string folder = ReceiveFolder();
                                Directory.CreateDirectory(folder);
                                foreach (var f in files.Values)
                                {
                                    f.Path = UniquePath(Path.Combine(folder, f.Name));
                                    f.Stream = new FileStream(f.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                                }
                                if (files.Count > 0)
                                {
                                    item = new DownloadItem
                                    {
                                        Id = "qs:recv", Upload = false, Total = files.Values.Sum(f => f.Size),
                                        Name = (files.Count == 1 ? files.Values.First().Name : string.Format(Loc.T("ls.nfiles"), files.Count)) + " â† " + from,
                                    };
                                    SetTransfer(item);
                                }
                                await conn.SendSharingAsync(Response(Sharing.Nearby.ConnectionResponseFrame.Types.Status.Accept), ct);
                            }
                            catch (OperationCanceledException) { }
                            catch (Exception ex) { ErrorLog.Write("QuickShare consent", ex); try { cts.Cancel(); } catch { } }
                        });
                        break;
                    }
                    case SV1.Types.FrameType.Cancel:
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("QuickShare receive from " + from, ex);
        }
        finally
        {
            Trace($"recv: session with {from} ended, completed={completed}");
            // Stop a pending consent wait and take its prompt down (the phone gave up).
            try { cts.Cancel(); } catch { }
            if (pendingAsk != null && ReferenceEquals(_state.Incoming, pendingAsk)) { _state.Incoming = null; _notify(); }
            foreach (var f in files.Values)
            {
                if (f.Stream != null) { try { f.Stream.Dispose(); } catch { } f.Stream = null; }
                // Partial files are useless: remove them.
                if (!completed && f.Path.Length > 0) try { File.Delete(f.Path); } catch { }
            }
            if (item != null) ClearTransfer(item);
            if (completed && files.Count > 0)
            {
                var saved = files.Values.Select(f => f.Path).Where(File.Exists).ToList();
                Received?.Invoke(saved, from);
                Done(null, string.Format(Loc.T("ls.received"), from),
                    saved.Count == 1 ? Path.GetFileName(saved[0]) : string.Format(Loc.T("ls.nfiles"), saved.Count));
            }
            else if (!completed && item != null)
            {
                _state.SetAlert(new AlertInfo { Icon = "\uE783", Title = Loc.T("ls.cancelled"), Subtitle = from, Accent = new SKColor(142, 142, 147) }, 4000);
                _notify();
            }
            if (completed) await conn.SendDisconnectionAsync();
        }
    }

    /// <summary>Text from the phone: links open in the browser, other text is copied to the clipboard.</summary>
    private void HandleText(Sharing.Nearby.TextMetadata meta, string value, string from)
    {
        if (meta.Type == Sharing.Nearby.TextMetadata.Types.Type.Url && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
            Done(null, string.Format(Loc.T("ls.received"), from), uri.Host);
            return;
        }
        TextReceived?.Invoke(value);
        Done(null, string.Format(Loc.T("ls.received"), from), Loc.T("qs.textcopied"));
    }

    /// <summary>Text to put on the clipboard (raised on a worker thread).</summary>
    public event Action<string>? TextReceived;

    private static string ReceiveFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Quick Share");

    private static string SafeName(string name)
    {
        name = Path.GetFileName(name.Replace('\\', '/').Split('/').LastOrDefault() ?? "");
        name = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return name.Length == 0 ? "arquivo" : name;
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

    // ---- island state ----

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

    private void Done(DownloadItem? item, string title, string subtitle)
    {
        if (item != null) ClearTransfer(item);
        _state.SetAlert(new AlertInfo { Icon = "\uE73E", Title = title, Subtitle = subtitle, Accent = new SKColor(48, 209, 88) }, 4000);
        _notify();
    }

    private void Fail(DownloadItem item, string why)
    {
        ClearTransfer(item);
        _state.SetAlert(new AlertInfo { Icon = "\uE783", Title = why, Subtitle = item.Name, Accent = new SKColor(255, 69, 58) }, 4500);
        _notify();
    }
}
