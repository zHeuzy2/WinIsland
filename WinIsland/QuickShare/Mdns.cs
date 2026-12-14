using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace WinIsland.QuickShare;

/// <summary>
/// A small multicast DNS (RFC 6762) responder and browser, just enough for
/// Quick Share: it answers queries for our own service instance (PTR, SRV,
/// TXT, A) and collects other instances of the same service type.
/// Windows' own mDNS stack shares UDP 5353 with us (SO_REUSEADDR).
/// </summary>
internal sealed class Mdns : IDisposable
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private const int Port = 5353;

    public sealed record Instance(string Name, string Host, int Port, IPAddress? Address, Dictionary<string, string> Txt);

    private readonly string _serviceType;     // "_FC9F5ED42C8A._tcp.local"
    private UdpClient? _udp;
    private Instance? _own;                    // what we advertise (null = not advertising)
    private readonly Dictionary<string, PartialInstance> _found = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A complete instance (name, port, address, TXT) was seen or refreshed.</summary>
    public event Action<Instance>? Found;

    private sealed class PartialInstance
    {
        public string Name = "";
        public string? Host;
        public int Port;
        public IPAddress? Address;
        public Dictionary<string, string>? Txt;
    }

    public Mdns(string serviceType) => _serviceType = serviceType.TrimEnd('.');

    public void Start()
    {
        var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
        foreach (var local in LocalIPv4())
            try { udp.JoinMulticastGroup(Group, local); } catch { }
        udp.MulticastLoopback = true;
        _udp = udp;
        _ = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>Starts answering for <paramref name="own"/> and announces it.</summary>
    public void Advertise(Instance own)
    {
        _own = own;
        _ = Task.Run(async () =>
        {
            // RFC 6762 Â§8.3: announce a couple of times, a second apart.
            for (int i = 0; i < 2; i++) { await SendAsync(BuildAnswer(_own)); await Task.Delay(1000); }
        });
    }

    /// <summary>Re-sends our records unsolicited (Android may have missed them; see rquickshare).</summary>
    public Task AnnounceAsync() => _own == null ? Task.CompletedTask : SendAsync(BuildAnswer(_own));

    /// <summary>Sends a PTR query for the service type (results arrive through <see cref="Found"/>).</summary>
    public Task QueryAsync()
    {
        var w = new DnsWriter();
        w.Header(id: 0, flags: 0, qd: 1, an: 0);
        w.Name(_serviceType);
        w.U16(12);      // PTR
        w.U16(0x0001);  // IN, multicast response
        return SendAsync(w.ToArray());
    }

    private async Task SendAsync(byte[] packet, IPEndPoint? to = null)
    {
        var udp = _udp;
        if (udp == null || packet.Length == 0) return;
        try { await udp.SendAsync(packet, packet.Length, to ?? new IPEndPoint(Group, Port)); } catch { }
    }

    private async Task ReceiveLoopAsync()
    {
        while (_udp != null)
        {
            UdpReceiveResult res;
            try { res = await _udp.ReceiveAsync(); }
            catch (ObjectDisposedException) { return; }
            catch { continue; }
            try { Handle(res.Buffer, res.RemoteEndPoint); } catch { /* malformed packet */ }
        }
    }

    private void Handle(byte[] data, IPEndPoint from)
    {
        var r = new DnsReader(data);
        r.Header(out _, out ushort flags, out int qd, out int an, out int ns, out int ar);
        bool isResponse = (flags & 0x8000) != 0;

        if (!isResponse)
        {
            // A query: answer if it asks for our service type or our instance.
            var own = _own;
            bool ask = false;
            for (int i = 0; i < qd; i++)
            {
                string qname = r.Name();
                r.U16(); r.U16();
                if (own != null && (qname.Equals(_serviceType, StringComparison.OrdinalIgnoreCase)
                                    || qname.Equals(own.Name + "." + _serviceType, StringComparison.OrdinalIgnoreCase)
                                    || qname.Equals(own.Host, StringComparison.OrdinalIgnoreCase)))
                    ask = true;
            }
            if (ask && own != null)
            {
                if (!LocalIPv4().Any(a => a.Equals(from.Address))) ErrorLog.Info("mDNS", $"answering query from {from}");
                var answer = BuildAnswer(own);
                _ = SendAsync(answer);
                // Legacy one-shot queriers (not from port 5353) need a unicast reply.
                if (from.Port != Port) _ = SendAsync(answer, from);
            }
            return;
        }

        // A response: collect records about instances of our service type.
        for (int i = 0; i < qd; i++) { r.Name(); r.U16(); r.U16(); }
        int total = an + ns + ar;
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < total; i++)
        {
            string name = r.Name();
            ushort type = r.U16();
            r.U16(); // class
            r.U32(); // ttl
            int len = r.U16();
            int end = r.Pos + len;
            switch (type)
            {
                case 12 when name.Equals(_serviceType, StringComparison.OrdinalIgnoreCase): // PTR
                {
                    string inst = r.Name();
                    string label = InstanceLabel(inst);
                    if (label.Length > 0 && (_own == null || label != _own.Name)) { Get(label); touched.Add(label); }
                    break;
                }
                case 33: // SRV
                {
                    string label = InstanceLabel(name);
                    r.U16(); r.U16();
                    int port = r.U16();
                    string target = r.Name();
                    if (label.Length > 0 && (_own == null || label != _own.Name))
                    {
                        var p = Get(label); p.Port = port; p.Host = target; touched.Add(label);
                    }
                    break;
                }
                case 16: // TXT
                {
                    string label = InstanceLabel(name);
                    if (label.Length > 0 && (_own == null || label != _own.Name))
                    {
                        var txt = new Dictionary<string, string>();
                        while (r.Pos < end)
                        {
                            int l = r.U8();
                            string kv = Encoding.UTF8.GetString(r.Bytes(l));
                            int eq = kv.IndexOf('=');
                            if (eq > 0) txt[kv[..eq]] = kv[(eq + 1)..];
                        }
                        Get(label).Txt = txt; touched.Add(label);
                    }
                    break;
                }
                case 1 when len == 4: // A
                    addresses[name] = new IPAddress(r.Bytes(4));
                    break;
            }
            r.Pos = end;
        }

        foreach (var label in touched)
        {
            var p = Get(label);
            if (p.Host != null && addresses.TryGetValue(p.Host, out var ip)) p.Address = ip;
            // Phones answer from their own address; use it when no A record came along.
            p.Address ??= from.Address;
            if (p.Port > 0 && p.Txt != null)
                Found?.Invoke(new Instance(p.Name, p.Host ?? "", p.Port, p.Address, p.Txt));
        }
    }

    private PartialInstance Get(string label)
    {
        if (!_found.TryGetValue(label, out var p)) _found[label] = p = new PartialInstance { Name = label };
        return p;
    }

    /// <summary>"NAME._FC9F5ED42C8A._tcp.local" -> "NAME" (empty for other types).</summary>
    private string InstanceLabel(string full)
    {
        string suffix = "." + _serviceType;
        return full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? full[..^suffix.Length] : "";
    }

    private byte[] BuildAnswer(Instance? own)
    {
        if (own == null) return Array.Empty<byte>();
        var w = new DnsWriter();
        int records = own.Address != null ? 4 : 3;
        w.Header(id: 0, flags: 0x8400, qd: 0, an: records);
        string inst = own.Name + "." + _serviceType;

        w.Name(_serviceType); w.U16(12); w.U16(0x0001); w.U32(4500);
        w.WithLength(() => w.Name(inst));

        w.Name(inst); w.U16(33); w.U16(0x8001); w.U32(120);
        w.WithLength(() => { w.U16(0); w.U16(0); w.U16((ushort)own.Port); w.Name(own.Host); });

        w.Name(inst); w.U16(16); w.U16(0x8001); w.U32(4500);
        w.WithLength(() =>
        {
            foreach (var (k, v) in own.Txt)
            {
                var b = Encoding.UTF8.GetBytes(k + "=" + v);
                w.U8((byte)Math.Min(255, b.Length));
                w.Raw(b.AsSpan(0, Math.Min(255, b.Length)));
            }
        });

        if (own.Address != null)
        {
            w.Name(own.Host); w.U16(1); w.U16(0x8001); w.U32(120);
            w.WithLength(() => w.Raw(own.Address.GetAddressBytes()));
        }
        return w.ToArray();
    }

    public static IEnumerable<IPAddress> LocalIPv4()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (!ni.SupportsMulticast) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork) yield return ua.Address;
        }
    }

    /// <summary>The LAN address the default route uses (what a phone on the same Wi-Fi can reach).</summary>
    public static IPAddress? PrimaryIPv4()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("192.0.2.1", 9); // no packet is sent; it only picks the route
            return (s.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch { return LocalIPv4().FirstOrDefault(); }
    }

    public void Dispose()
    {
        var u = _udp;
        _udp = null;
        u?.Dispose();
    }

    // ---- DNS wire format ----

    private sealed class DnsWriter
    {
        private readonly List<byte> _b = new();
        public void U8(byte v) => _b.Add(v);
        public void U16(ushort v) { _b.Add((byte)(v >> 8)); _b.Add((byte)v); }
        public void U32(uint v) { U16((ushort)(v >> 16)); U16((ushort)v); }
        public void Raw(ReadOnlySpan<byte> s) { foreach (var x in s) _b.Add(x); }
        public void Header(ushort id, ushort flags, int qd, int an) { U16(id); U16(flags); U16((ushort)qd); U16((ushort)an); U16(0); U16(0); }
        public void Name(string name)
        {
            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var b = Encoding.UTF8.GetBytes(label);
                U8((byte)Math.Min(63, b.Length));
                Raw(b.AsSpan(0, Math.Min(63, b.Length)));
            }
            U8(0);
        }
        /// <summary>Writes a 2-byte RDATA length followed by whatever <paramref name="body"/> writes.</summary>
        public void WithLength(Action body)
        {
            int at = _b.Count;
            U16(0);
            body();
            int len = _b.Count - at - 2;
            _b[at] = (byte)(len >> 8);
            _b[at + 1] = (byte)len;
        }
        public byte[] ToArray() => _b.ToArray();
    }

    private sealed class DnsReader
    {
        private readonly byte[] _d;
        public int Pos;
        public DnsReader(byte[] d) => _d = d;
        public byte U8() => _d[Pos++];
        public ushort U16() { var v = (ushort)(_d[Pos] << 8 | _d[Pos + 1]); Pos += 2; return v; }
        public uint U32() { uint v = (uint)(U16() << 16) | U16(); return v; }
        public byte[] Bytes(int n) { var b = _d.AsSpan(Pos, n).ToArray(); Pos += n; return b; }
        public void Header(out ushort id, out ushort flags, out int qd, out int an, out int ns, out int ar)
        { id = U16(); flags = U16(); qd = U16(); an = U16(); ns = U16(); ar = U16(); }

        /// <summary>Reads a (possibly compressed) domain name.</summary>
        public string Name()
        {
            var parts = new List<string>();
            int pos = Pos, jumps = 0;
            bool jumped = false;
            while (true)
            {
                int len = _d[pos];
                if (len == 0) { pos++; break; }
                if ((len & 0xC0) == 0xC0)
                {
                    int ptr = ((len & 0x3F) << 8) | _d[pos + 1];
                    if (!jumped) Pos = pos + 2;
                    jumped = true;
                    pos = ptr;
                    if (++jumps > 20) throw new InvalidDataException("name loop");
                    continue;
                }
                parts.Add(Encoding.UTF8.GetString(_d, pos + 1, len));
                pos += 1 + len;
            }
            if (!jumped) Pos = pos;
            return string.Join('.', parts);
        }
    }
}
