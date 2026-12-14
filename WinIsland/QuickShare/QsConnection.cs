using System.Net.Sockets;
using System.Security.Cryptography;
using Google.Protobuf;
using Location.Nearby.Connections;
using Securegcm;
using Securemessage;
using SFrame = Sharing.Nearby.Frame;

namespace WinIsland.QuickShare;

/// <summary>
/// One Quick Share (Nearby Share) connection over TCP: length-prefixed
/// frames, the UKEY2 handshake (P-256 ECDH, SHA-512 commitment), and the
/// "SecureMessage" layer (AES-256-CBC + HMAC-SHA256, sequence numbers) that
/// every frame after the handshake travels in. Protocol notes:
/// https://github.com/grishka/NearDrop/blob/master/PROTOCOL.md
/// </summary>
internal sealed class QsConnection : IDisposable
{
    public const int MaxFrame = 5 * 1024 * 1024;

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    public readonly bool IsServer;

    private byte[]? _decryptKey, _encryptKey, _recvHmac, _sendHmac;
    private int _sendSeq, _recvSeq;
    public bool Encrypted { get; private set; }
    public string Pin { get; private set; } = "";

    // Reassembly of BYTES payloads (negotiation messages).
    private readonly Dictionary<long, MemoryStream> _bytes = new();

    public QsConnection(TcpClient tcp, bool isServer)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        IsServer = isServer;
    }

    // ---------------------------------------------------------------------
    // Framing
    // ---------------------------------------------------------------------

    public async Task<byte[]> ReadFrameAsync(CancellationToken ct)
    {
        var head = new byte[4];
        await _stream.ReadExactlyAsync(head, ct);
        int len = head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3];
        if (len <= 0 || len > MaxFrame) throw new InvalidDataException("bad frame length " + len);
        var buf = new byte[len];
        await _stream.ReadExactlyAsync(buf, ct);
        return buf;
    }

    public async Task WriteFrameAsync(byte[] data, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try { await WriteFrameUnlockedAsync(data, ct); }
        finally { _writeLock.Release(); }
    }

    private async Task WriteFrameUnlockedAsync(byte[] data, CancellationToken ct)
    {
        var head = new byte[] { (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length };
        await _stream.WriteAsync(head, ct);
        await _stream.WriteAsync(data, ct);
    }

    // ---------------------------------------------------------------------
    // UKEY2
    // ---------------------------------------------------------------------

    private ECDiffieHellman? _ecdh;
    private byte[]? _clientInitRaw, _serverInitRaw, _clientFinishRaw;
    private byte[]? _commitment;

    private GenericPublicKey OwnPublicKey()
    {
        var p = _ecdh!.ExportParameters(false).Q;
        return new GenericPublicKey
        {
            Type = PublicKeyType.EcP256,
            EcP256PublicKey = new EcP256PublicKey { X = ByteString.CopyFrom(Signed(p.X!)), Y = ByteString.CopyFrom(Signed(p.Y!)) },
        };
    }

    /// <summary>Java BigInteger.toByteArray style: a leading 0 when the top bit is set.</summary>
    private static byte[] Signed(byte[] magnitude) =>
        (magnitude[0] & 0x80) != 0 ? new byte[] { 0 }.Concat(magnitude).ToArray() : magnitude;

    /// <summary>Exactly 32 bytes: strips sign bytes, left-pads short values.</summary>
    private static byte[] Fixed32(ByteString b)
    {
        var a = b.ToByteArray();
        if (a.Length > 32) return a[^32..];
        if (a.Length == 32) return a;
        var r = new byte[32];
        Array.Copy(a, 0, r, 32 - a.Length, a.Length);
        return r;
    }

    // ---- client side ----

    /// <summary>Client: builds ClientFinished up front (its hash is committed in ClientInit) and returns ClientInit.</summary>
    public byte[] BuildClientInit()
    {
        _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var finish = new Ukey2Message
        {
            MessageType = Ukey2Message.Types.Type.ClientFinish,
            MessageData = new Ukey2ClientFinished { PublicKey = OwnPublicKey().ToByteString() }.ToByteString(),
        };
        _clientFinishRaw = finish.ToByteArray();

        var init = new Ukey2ClientInit
        {
            Version = 1,
            Random = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32)),
            NextProtocol = "AES_256_CBC-HMAC_SHA256",
        };
        init.CipherCommitments.Add(new Ukey2ClientInit.Types.CipherCommitment
        {
            HandshakeCipher = Ukey2HandshakeCipher.P256Sha512,
            Commitment = ByteString.CopyFrom(SHA512.HashData(_clientFinishRaw)),
        });
        _clientInitRaw = new Ukey2Message { MessageType = Ukey2Message.Types.Type.ClientInit, MessageData = init.ToByteString() }.ToByteArray();
        return _clientInitRaw;
    }

    /// <summary>Client: processes ServerInit, derives the keys and returns the ClientFinished to send.</summary>
    public byte[] ProcessServerInit(byte[] raw)
    {
        _serverInitRaw = raw;
        var msg = Ukey2Message.Parser.ParseFrom(raw);
        if (msg.MessageType != Ukey2Message.Types.Type.ServerInit) throw new InvalidDataException("expected ServerInit");
        var init = Ukey2ServerInit.Parser.ParseFrom(msg.MessageData);
        if (init.Version != 1 || init.Random.Length != 32 || init.HandshakeCipher != Ukey2HandshakeCipher.P256Sha512)
            throw new InvalidDataException("unsupported ServerInit");
        Derive(GenericPublicKey.Parser.ParseFrom(init.PublicKey));
        return _clientFinishRaw!;
    }

    // ---- server side ----

    /// <summary>Server: validates ClientInit and returns the ServerInit to send.</summary>
    public byte[] ProcessClientInit(byte[] raw)
    {
        _clientInitRaw = raw;
        var msg = Ukey2Message.Parser.ParseFrom(raw);
        if (msg.MessageType != Ukey2Message.Types.Type.ClientInit) throw new InvalidDataException("expected ClientInit");
        var init = Ukey2ClientInit.Parser.ParseFrom(msg.MessageData);
        if (init.Version != 1 || init.Random.Length != 32) throw new InvalidDataException("bad ClientInit");
        if (init.NextProtocol != "AES_256_CBC-HMAC_SHA256") throw new InvalidDataException("unsupported next protocol");
        var c = init.CipherCommitments.FirstOrDefault(x => x.HandshakeCipher == Ukey2HandshakeCipher.P256Sha512)
                ?? throw new InvalidDataException("no P256 commitment");
        _commitment = c.Commitment.ToByteArray();

        _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var serverInit = new Ukey2ServerInit
        {
            Version = 1,
            Random = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32)),
            HandshakeCipher = Ukey2HandshakeCipher.P256Sha512,
            PublicKey = OwnPublicKey().ToByteString(),
        };
        _serverInitRaw = new Ukey2Message { MessageType = Ukey2Message.Types.Type.ServerInit, MessageData = serverInit.ToByteString() }.ToByteArray();
        return _serverInitRaw;
    }

    /// <summary>Server: checks ClientFinished against the commitment and derives the keys.</summary>
    public void ProcessClientFinish(byte[] raw)
    {
        if (!CryptographicOperations.FixedTimeEquals(SHA512.HashData(raw), _commitment))
            throw new CryptographicException("UKEY2 commitment mismatch");
        var msg = Ukey2Message.Parser.ParseFrom(raw);
        if (msg.MessageType != Ukey2Message.Types.Type.ClientFinish) throw new InvalidDataException("expected ClientFinish");
        var fin = Ukey2ClientFinished.Parser.ParseFrom(msg.MessageData);
        Derive(GenericPublicKey.Parser.ParseFrom(fin.PublicKey));
    }

    private static readonly byte[] D2DSalt = Convert.FromHexString("82AA55A0D397F88346CA1CEE8D3909B95F13FA7DEB1D4AB38376B8256DA85510");
    private static readonly byte[] SmsgSalt = SHA256.HashData("SecureMessage"u8.ToArray());

    private void Derive(GenericPublicKey peer)
    {
        if (peer.EcP256PublicKey == null) throw new InvalidDataException("peer key is not P-256");
        using var peerKey = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Fixed32(peer.EcP256PublicKey.X), Y = Fixed32(peer.EcP256PublicKey.Y) },
        });
        byte[] shared = _ecdh!.DeriveRawSecretAgreement(peerKey.PublicKey);
        byte[] dhs = SHA256.HashData(shared);
        byte[] info = _clientInitRaw!.Concat(_serverInitRaw!).ToArray();
        byte[] auth = HKDF.DeriveKey(HashAlgorithmName.SHA256, dhs, 32, "UKEY2 v1 auth"u8.ToArray(), info);
        byte[] next = HKDF.DeriveKey(HashAlgorithmName.SHA256, dhs, 32, "UKEY2 v1 next"u8.ToArray(), info);
        Pin = PinFromAuth(auth);

        byte[] d2dClient = HKDF.DeriveKey(HashAlgorithmName.SHA256, next, 32, D2DSalt, "client"u8.ToArray());
        byte[] d2dServer = HKDF.DeriveKey(HashAlgorithmName.SHA256, next, 32, D2DSalt, "server"u8.ToArray());
        byte[] clientKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, d2dClient, 32, SmsgSalt, "ENC:2"u8.ToArray());
        byte[] clientHmac = HKDF.DeriveKey(HashAlgorithmName.SHA256, d2dClient, 32, SmsgSalt, "SIG:1"u8.ToArray());
        byte[] serverKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, d2dServer, 32, SmsgSalt, "ENC:2"u8.ToArray());
        byte[] serverHmac = HKDF.DeriveKey(HashAlgorithmName.SHA256, d2dServer, 32, SmsgSalt, "SIG:1"u8.ToArray());

        if (IsServer) { _decryptKey = clientKey; _recvHmac = clientHmac; _encryptKey = serverKey; _sendHmac = serverHmac; }
        else { _decryptKey = serverKey; _recvHmac = serverHmac; _encryptKey = clientKey; _sendHmac = clientHmac; }
    }

    /// <summary>The 4-digit code both screens show (Chromium's algorithm).</summary>
    private static string PinFromAuth(byte[] auth)
    {
        int hash = 0, mult = 1;
        foreach (byte b in auth)
        {
            hash = (hash + (sbyte)b * mult) % 9973;
            mult = (mult * 31) % 9973;
        }
        return Math.Abs(hash).ToString("D4");
    }

    public void EnableEncryption() => Encrypted = true;

    // ---------------------------------------------------------------------
    // Secure messages
    // ---------------------------------------------------------------------

    public async Task SendOfflineAsync(OfflineFrame frame, CancellationToken ct = default)
    {
        if (!Encrypted) { await WriteFrameAsync(frame.ToByteArray(), ct); return; }
        // Sequence number, encryption and the write happen under one lock: two
        // senders (keep-alives, file chunks, the consent reply) must never put
        // frames on the wire out of sequence order.
        await _writeLock.WaitAsync(ct);
        try
        {
            var d2d = new DeviceToDeviceMessage { SequenceNumber = ++_sendSeq, Message = frame.ToByteString() };
            byte[] iv = RandomNumberGenerator.GetBytes(16);
            byte[] body;
            using (var aes = Aes.Create()) { aes.Key = _encryptKey!; body = aes.EncryptCbc(d2d.ToByteArray(), iv, PaddingMode.PKCS7); }
            var hb = new HeaderAndBody
            {
                Header = new Header
                {
                    EncryptionScheme = EncScheme.Aes256Cbc,
                    SignatureScheme = SigScheme.HmacSha256,
                    Iv = ByteString.CopyFrom(iv),
                    PublicMetadata = new GcmMetadata { Type = Securegcm.Type.DeviceToDeviceMessage, Version = 1 }.ToByteString(),
                },
                Body = ByteString.CopyFrom(body),
            };
            byte[] hbBytes = hb.ToByteArray();
            var sm = new SecureMessage
            {
                HeaderAndBody = ByteString.CopyFrom(hbBytes),
                Signature = ByteString.CopyFrom(HMACSHA256.HashData(_sendHmac!, hbBytes)),
            };
            await WriteFrameUnlockedAsync(sm.ToByteArray(), ct);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>Reads the next frame after the handshake and decrypts it to an offline frame.</summary>
    public async Task<OfflineFrame> ReadOfflineAsync(CancellationToken ct)
    {
        byte[] raw = await ReadFrameAsync(ct);
        if (!Encrypted) return OfflineFrame.Parser.ParseFrom(raw);
        var sm = SecureMessage.Parser.ParseFrom(raw);
        byte[] hbBytes = sm.HeaderAndBody.ToByteArray();
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_recvHmac!, hbBytes), sm.Signature.Span))
            throw new CryptographicException("bad HMAC");
        var hb = HeaderAndBody.Parser.ParseFrom(hbBytes);
        byte[] plain;
        using (var aes = Aes.Create()) { aes.Key = _decryptKey!; plain = aes.DecryptCbc(hb.Body.ToByteArray(), hb.Header.Iv.ToByteArray(), PaddingMode.PKCS7); }
        var d2d = DeviceToDeviceMessage.Parser.ParseFrom(plain);
        if (d2d.SequenceNumber != ++_recvSeq) throw new InvalidDataException($"sequence {d2d.SequenceNumber}, expected {_recvSeq}");
        return OfflineFrame.Parser.ParseFrom(d2d.Message);
    }

    // ---------------------------------------------------------------------
    // Payload layer
    // ---------------------------------------------------------------------

    private static OfflineFrame Wrap(PayloadTransferFrame t) => new()
    {
        Version = OfflineFrame.Types.Version.V1,
        V1 = new V1Frame { Type = V1Frame.Types.FrameType.PayloadTransfer, PayloadTransfer = t },
    };

    /// <summary>Sends a sharing frame as a BYTES payload (one chunk + an empty last chunk, like Android).</summary>
    public async Task SendSharingAsync(SFrame frame, CancellationToken ct = default)
    {
        byte[] data = frame.ToByteArray();
        long id = RandomNumberGenerator.GetInt32(int.MaxValue) * 4096L + RandomNumberGenerator.GetInt32(4096);
        var header = new PayloadTransferFrame.Types.PayloadHeader { Id = id, Type = PayloadTransferFrame.Types.PayloadHeader.Types.PayloadType.Bytes, TotalSize = data.Length, IsSensitive = false };
        await SendOfflineAsync(Wrap(new PayloadTransferFrame
        {
            PacketType = PayloadTransferFrame.Types.PacketType.Data, PayloadHeader = header,
            PayloadChunk = new PayloadTransferFrame.Types.PayloadChunk { Offset = 0, Flags = 0, Body = ByteString.CopyFrom(data) },
        }), ct);
        await SendOfflineAsync(Wrap(new PayloadTransferFrame
        {
            PacketType = PayloadTransferFrame.Types.PacketType.Data, PayloadHeader = header,
            PayloadChunk = new PayloadTransferFrame.Types.PayloadChunk { Offset = data.Length, Flags = 1 },
        }), ct);
    }

    public Task SendFileChunkAsync(long payloadId, long totalSize, long offset, ReadOnlyMemory<byte> body, bool last, CancellationToken ct) =>
        SendOfflineAsync(Wrap(new PayloadTransferFrame
        {
            PacketType = PayloadTransferFrame.Types.PacketType.Data,
            PayloadHeader = new PayloadTransferFrame.Types.PayloadHeader
            {
                Id = payloadId, Type = PayloadTransferFrame.Types.PayloadHeader.Types.PayloadType.File, TotalSize = totalSize, IsSensitive = false,
            },
            PayloadChunk = new PayloadTransferFrame.Types.PayloadChunk { Offset = offset, Flags = last ? 1 : 0, Body = ByteString.CopyFrom(body.Span) },
        }), ct);

    /// <summary>
    /// Feeds a payload-transfer frame in. Returns a sharing frame when a BYTES
    /// payload completes (null otherwise); FILE chunks are left to the caller.
    /// </summary>
    public SFrame? TakeBytesPayload(PayloadTransferFrame t, out byte[]? rawBytes)
    {
        rawBytes = null;
        if (t.PayloadHeader?.Type != PayloadTransferFrame.Types.PayloadHeader.Types.PayloadType.Bytes) return null;
        long id = t.PayloadHeader.Id;
        if (t.PayloadHeader.TotalSize > MaxFrame) throw new InvalidDataException("payload too large");
        if (!_bytes.TryGetValue(id, out var ms)) _bytes[id] = ms = new MemoryStream();
        if (t.PayloadChunk.Offset != ms.Length) throw new InvalidDataException("bad chunk offset");
        if (t.PayloadChunk.HasBody) ms.Write(t.PayloadChunk.Body.Span);
        if ((t.PayloadChunk.Flags & 1) == 0) return null;
        _bytes.Remove(id);
        rawBytes = ms.ToArray();
        try { return SFrame.Parser.ParseFrom(rawBytes); }
        catch { return null; } // a text payload, not a frame
    }

    // ---------------------------------------------------------------------
    // Control frames
    // ---------------------------------------------------------------------

    public Task SendKeepAliveAsync(bool ack) => SendOfflineAsync(new OfflineFrame
    {
        Version = OfflineFrame.Types.Version.V1,
        V1 = new V1Frame { Type = V1Frame.Types.FrameType.KeepAlive, KeepAlive = new KeepAliveFrame { Ack = ack } },
    });

    public async Task SendDisconnectionAsync()
    {
        try
        {
            await SendOfflineAsync(new OfflineFrame
            {
                Version = OfflineFrame.Types.Version.V1,
                V1 = new V1Frame { Type = V1Frame.Types.FrameType.Disconnection, Disconnection = new DisconnectionFrame() },
            });
        }
        catch { }
    }

    public static OfflineFrame ConnectionResponse() => new()
    {
        Version = OfflineFrame.Types.Version.V1,
        V1 = new V1Frame
        {
            Type = V1Frame.Types.FrameType.ConnectionResponse,
            ConnectionResponse = new ConnectionResponseFrame
            {
                Response = ConnectionResponseFrame.Types.ResponseStatus.Accept,
                Status = 0,
                OsInfo = new OsInfo { Type = OsInfo.Types.OsType.Windows },
            },
        },
    };

    public void Dispose()
    {
        try { _tcp.Close(); } catch { }
        _ecdh?.Dispose();
    }
}
