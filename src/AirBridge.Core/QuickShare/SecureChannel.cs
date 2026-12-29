using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Core.QuickShare;

/// <summary>
/// The encrypted connection of Quick Share: length-prefixed messages, the UKEY2 key exchange (P-256, SHA-512 commitment) and
/// AES-256-CBC + HMAC-SHA256 with sequence numbers. The exchange has no certificates; the four-digit code both screens show is what
/// protects against somebody in the middle.
/// </summary>
internal sealed class SecureChannel : IDisposable
{
    private const int MaxFrame = 5 * 1024 * 1024, MaxHandshakeFrame = 64 * 1024;
    private const int P256Sha512 = 100;
    private const string NextProtocol = "AES_256_CBC-HMAC_SHA256";
    private static readonly byte[] D2DSalt = SHA256.HashData("D2D"u8), MessageSalt = SHA256.HashData("SecureMessage"u8);

    private readonly TcpClient _tcp;
    private readonly Stream _s;
    private readonly SemaphoreSlim _write = new(1, 1);
    private byte[]? _sendKey, _sendMac, _receiveKey, _receiveMac;
    private int _sent, _received;

    /// <summary>Four digits, the same on both devices.</summary>
    public string Pin { get; private set; } = "";

    public SecureChannel(TcpClient tcp) { _tcp = tcp; _s = tcp.GetStream(); tcp.NoDelay = true; }
    public void Dispose() => _tcp.Dispose();

    // ------------------------------------------------------------------------------------ plain frames

    public async Task SendRawAsync(byte[] message, CancellationToken ct)
    {
        var all = new byte[message.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(all, message.Length);
        message.CopyTo(all, 4);
        await _s.WriteAsync(all, ct).ConfigureAwait(false);
    }

    public async Task<byte[]> ReceiveRawAsync(int max, CancellationToken ct)
    {
        var head = new byte[4];
        await _s.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        int n = BinaryPrimitives.ReadInt32BigEndian(head);
        if (n < 0 || n > max) throw new InvalidDataException("Message too long.");
        var body = new byte[n];
        await _s.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return body;
    }

    public Task<byte[]> ReceiveHandshakeAsync(CancellationToken ct) => ReceiveRawAsync(MaxHandshakeFrame, ct);

    // ------------------------------------------------------------------------------------ UKEY2

    private static byte[] Ukey2(int type, PbWriter data) => new PbWriter().Int(1, type).Message(2, data).ToArray();

    private static PbMessage OpenUkey2(byte[] raw, int type)
    {
        var m = PbMessage.Parse(raw);
        if (m.Int(1) != type) throw new InvalidDataException("Unexpected handshake message.");
        return m.Message(2) ?? throw new InvalidDataException("Empty handshake message.");
    }

    /// <summary>Coordinates are signed big-endian numbers: a leading zero keeps large ones positive.</summary>
    private static byte[] Signed(byte[] n) => n[0] >= 0x80 ? new byte[] { 0 }.Concat(n).ToArray() : n;

    private static byte[] Coordinate(byte[] signed)
    {
        var t = signed.AsSpan().TrimStart((byte)0);
        if (t.Length > 32) throw new InvalidDataException("Bad key.");
        var r = new byte[32];
        t.CopyTo(r.AsSpan(32 - t.Length));
        return r;
    }

    private static byte[] ExportKey(ECDiffieHellman key)
    {
        var q = key.ExportParameters(false).Q;
        return new PbWriter().Int(1, 1 /* EC_P256 */).Message(2, new PbWriter().Bytes(1, Signed(q.X!)).Bytes(2, Signed(q.Y!))).ToArray();
    }

    private static byte[] Agree(ECDiffieHellman own, byte[] other)
    {
        var point = PbMessage.Parse(other).Message(2) ?? throw new InvalidDataException("Bad key.");
        // Importing checks that the point is on the curve.
        using var peer = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = Coordinate(point.Bytes(1)), Y = Coordinate(point.Bytes(2)) } });
        return own.DeriveKeyFromHash(peer.PublicKey, HashAlgorithmName.SHA256);
    }

    public async Task HandshakeAsServerAsync(byte[] clientInit, CancellationToken ct)
    {
        var init = OpenUkey2(clientInit, 2);
        if (init.Int(1) != 1 || init.Bytes(2).Length != 32) throw new InvalidDataException("Unsupported handshake.");
        byte[] commitment = init.Messages(3).FirstOrDefault(c => c.Int(1) == P256Sha512)?.Bytes(2) ?? throw new InvalidDataException("No common cipher.");
        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] serverInit = Ukey2(3, new PbWriter().Int(1, 1).Bytes(2, RandomNumberGenerator.GetBytes(32)).Int(3, P256Sha512).Bytes(4, ExportKey(own)));
        await SendRawAsync(serverInit, ct).ConfigureAwait(false);

        byte[] finish = await ReceiveHandshakeAsync(ct).ConfigureAwait(false);
        // The client promised its key before it saw ours; otherwise it could search for one that gives the same four digits.
        if (!CryptographicOperations.FixedTimeEquals(SHA512.HashData(finish), commitment)) throw new CryptographicException("The other device changed its key.");
        Derive(Agree(own, OpenUkey2(finish, 4).Bytes(1)), clientInit, serverInit, isServer: true);
    }

    public async Task HandshakeAsClientAsync(CancellationToken ct)
    {
        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] finish = Ukey2(4, new PbWriter().Bytes(1, ExportKey(own)));
        byte[] clientInit = Ukey2(2, new PbWriter().Int(1, 1).Bytes(2, RandomNumberGenerator.GetBytes(32))
            .Message(3, new PbWriter().Int(1, P256Sha512).Bytes(2, SHA512.HashData(finish))).Text(4, NextProtocol));
        await SendRawAsync(clientInit, ct).ConfigureAwait(false);

        byte[] serverInit = await ReceiveHandshakeAsync(ct).ConfigureAwait(false);
        var init = OpenUkey2(serverInit, 3);
        if (init.Int(1) != 1 || init.Int(3) != P256Sha512 || init.Bytes(2).Length != 32) throw new InvalidDataException("Unsupported handshake.");
        byte[] shared = Agree(own, init.Bytes(4));
        await SendRawAsync(finish, ct).ConfigureAwait(false);
        Derive(shared, clientInit, serverInit, isServer: false);
    }

    private void Derive(byte[] shared, byte[] clientInit, byte[] serverInit, bool isServer)
    {
        static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info) => HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt, info);
        byte[] both = clientInit.Concat(serverInit).ToArray();
        byte[] auth = Hkdf(shared, "UKEY2 v1 auth"u8.ToArray(), both), next = Hkdf(shared, "UKEY2 v1 next"u8.ToArray(), both);
        byte[] client = Hkdf(next, D2DSalt, "client"u8.ToArray()), server = Hkdf(next, D2DSalt, "server"u8.ToArray());
        byte[] enc = "ENC:2"u8.ToArray(), sig = "SIG:1"u8.ToArray();
        var (mine, theirs) = isServer ? (server, client) : (client, server);
        _sendKey = Hkdf(mine, MessageSalt, enc); _sendMac = Hkdf(mine, MessageSalt, sig);
        _receiveKey = Hkdf(theirs, MessageSalt, enc); _receiveMac = Hkdf(theirs, MessageSalt, sig);
        Pin = PinOf(auth);
    }

    internal static string PinOf(byte[] auth)
    {
        int hash = 0, multiplier = 1;
        foreach (byte b in auth) { hash = (hash + (sbyte)b * multiplier) % 9973; multiplier = multiplier * 31 % 9973; }
        return Math.Abs(hash).ToString("0000");
    }

    // ------------------------------------------------------------------------------------ encrypted frames

    public async Task SendAsync(byte[] offlineFrame, CancellationToken ct)
    {
        await _write.WaitAsync(ct).ConfigureAwait(false);
        // A message that has been started is finished even when the transfer is cancelled now, or "cancelled" could not be sent after it.
        using var late = new CancellationTokenSource();
        await using var _ = ct.Register(() => { try { late.CancelAfter(1500); } catch (ObjectDisposedException) { } });
        try
        {
            byte[] plain = new PbWriter().Bytes(1, offlineFrame).Int(2, ++_sent).ToArray(), iv = RandomNumberGenerator.GetBytes(16);
            using var aes = Aes.Create();
            aes.Key = _sendKey!;
            byte[] metadata = new PbWriter().Int(1, 13 /* DEVICE_TO_DEVICE_MESSAGE */).Int(2, 1).ToArray();
            byte[] headerAndBody = new PbWriter()
                .Message(1, new PbWriter().Int(1, 1 /* HMAC_SHA256 */).Int(2, 2 /* AES_256_CBC */).Bytes(5, iv).Bytes(6, metadata))
                .Bytes(2, aes.EncryptCbc(plain, iv)).ToArray();
            await SendRawAsync(new PbWriter().Bytes(1, headerAndBody).Bytes(2, HMACSHA256.HashData(_sendMac!, headerAndBody)).ToArray(), late.Token).ConfigureAwait(false);
        }
        finally { _write.Release(); }
    }

    public async Task<PbMessage> ReceiveAsync(CancellationToken ct)
    {
        var m = PbMessage.Parse(await ReceiveRawAsync(MaxFrame, ct).ConfigureAwait(false));
        byte[] headerAndBody = m.Bytes(1);
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_receiveMac!, headerAndBody), m.Bytes(2))) throw new CryptographicException("A message was damaged or forged.");
        var hb = PbMessage.Parse(headerAndBody);
        var header = hb.Message(1) ?? throw new InvalidDataException("No header.");
        if (header.Int(1) != 1 || header.Int(2) != 2 || header.Bytes(5).Length != 16) throw new InvalidDataException("Unsupported encryption.");
        using var aes = Aes.Create();
        aes.Key = _receiveKey!;
        var d2d = PbMessage.Parse(aes.DecryptCbc(hb.Bytes(2), header.Bytes(5)));
        if (d2d.Int(2) != ++_received) throw new CryptographicException("A message is missing or repeated.");
        return PbMessage.Parse(d2d.Bytes(1));
    }
}
