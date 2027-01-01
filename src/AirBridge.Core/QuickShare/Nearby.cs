using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Core.QuickShare;

/// <summary>A Wi-Fi network that this PC opens itself. Dispose = no longer needed.</summary>
public sealed class DirectLink : IDisposable
{
    private Action? _close;
    public string Ssid { get; }
    public string Password { get; }
    /// <summary>Address of this PC in that network.</summary>
    public IPAddress Address { get; }
    public DirectLink(string ssid, string password, IPAddress address, Action close) { Ssid = ssid; Password = password; Address = address; _close = close; }
    public void Dispose() => Interlocked.Exchange(ref _close, null)?.Invoke();
}

/// <summary>What this PC announces over Bluetooth, in the three forms that phones understand.</summary>
public sealed record BluetoothAdvert(byte[] Header, byte[] Full);

/// <summary>Bluetooth and direct Wi-Fi of this PC. The app implements it with the Windows APIs; tests use a stand-in.</summary>
public interface INearbyRadio
{
    /// <summary>UUID (version 3) of "NearbySharing": where both sides offer their Bluetooth connection.</summary>
    static readonly Guid CallId = new("a82efa21-ae5c-3dde-9bbc-f16da7b16c5a");

    /// <summary>Address of the Bluetooth adapter; null = none, or switched off.</summary>
    Task<byte[]?> GetAddressAsync();
    /// <summary>Lets phones find this PC and connect to it.</summary>
    Task StartAsync(Func<bool, BluetoothAdvert> advert);
    void Stop();
    /// <summary>Look for phones that receive or send (only while somebody looks at the list).</summary>
    void Listen(bool on);

    /// <summary>A phone connected.</summary>
    event Action<Stream>? Connected;
    /// <summary>Announcement of a receiving device, and a way to read the long form if this was only the short one.</summary>
    event Action<byte[], Func<Task<byte[]?>>>? Heard;
    /// <summary>A phone nearby has its share sheet open.</summary>
    event Action? SharingHeard;

    Task<Stream> ConnectAsync(string mac, CancellationToken ct);
    Task<DirectLink> OpenLinkAsync(CancellationToken ct);
    /// <summary>Joins the Wi-Fi that the other device opened. Dispose = go back.</summary>
    Task<IDisposable> JoinAsync(string ssid, string password, CancellationToken ct);
}

/// <summary>
/// The announcements of Quick Share over Bluetooth, as published in Google's "nearby" repository (Apache 2.0): the connection layer's
/// announcement, wrapped for Bluetooth, and a 17-byte header for phones that can only see short ones and read the rest over a connection.
/// </summary>
internal static class Nearby
{
    private const string ServiceName = "NearbySharing";
    public const byte VersionAndTopology = 0x23;
    private static readonly byte[] ServiceHash = { 0xFC, 0x9F, 0x5E };

    public static byte[] Announcement(string endpointId, byte[] info, byte[] mac)
    {
        using var s = new MemoryStream();
        s.WriteByte(VersionAndTopology); s.Write(ServiceHash); s.Write(Encoding.ASCII.GetBytes(endpointId));
        s.WriteByte((byte)info.Length); s.Write(info); s.Write(mac.Length == 6 ? mac : new byte[6]);
        s.WriteByte(0); s.WriteByte(0);                      // no ultra-wideband address, no further fields
        byte[] inner = s.ToArray();

        using var o = new MemoryStream();
        o.WriteByte(2 << 5 | 2 << 2); o.Write(ServiceHash);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, inner.Length);
        o.Write(length); o.Write(inner); o.Write(RandomNumberGenerator.GetBytes(2));
        return o.ToArray();
    }

    public static byte[] Header(byte[] announcement, bool longFormOnAir, byte[]? salt = null)
    {
        salt ??= RandomNumberGenerator.GetBytes(128);
        var r = new byte[17];
        r[0] = (byte)(2 << 5 | (longFormOnAir ? 1 << 4 : 0) | 1);                // one slot
        AddToFilter(r.AsSpan(1, 10), salt);
        AddToFilter(r.AsSpan(1, 10), Encoding.ASCII.GetBytes(ServiceName));
        byte[] first = SHA256.HashData(salt)[..4];
        SHA256.HashData(first.Concat(announcement).ToArray()).AsSpan(0, 4).CopyTo(r.AsSpan(11));
        return r;                                                                // the last two bytes: no low-energy channel
    }

    public static bool FilterHas(ReadOnlySpan<byte> filter, byte[] value)
    {
        Span<byte> one = stackalloc byte[10];
        AddToFilter(one, value);
        for (int i = 0; i < 10; i++) if ((filter[i] & one[i]) != one[i]) return false;
        return true;
    }

    private static void AddToFilter(Span<byte> filter, byte[] value)
    {
        ulong hash = Murmur(value);
        int a = (int)hash, b = (int)(hash >> 32);
        for (int i = 1; i <= 5; i++)
        {
            int c = unchecked(a + i * b);
            if (c < 0) c = ~c;
            filter[c % 80 / 8] |= (byte)(1 << c % 80 % 8);
        }
    }

    /// <summary>The low half of MurmurHash3 x64 128, seed 0.</summary>
    internal static ulong Murmur(byte[] data)
    {
        const ulong c1 = 0x87c37b91114253d5, c2 = 0x4cf5ad432745937f;
        static ulong Mix(ulong k) { k ^= k >> 33; k *= 0xff51afd7ed558ccd; k ^= k >> 33; k *= 0xc4ceb9fe1a85ec53; return k ^ k >> 33; }
        ulong h1 = 0, h2 = 0;
        int blocks = data.Length / 16;
        for (int i = 0; i < blocks; i++)
        {
            ulong k1 = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i * 16)), k2 = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i * 16 + 8));
            h1 ^= ulong.RotateLeft(k1 * c1, 31) * c2; h1 = (ulong.RotateLeft(h1, 27) + h2) * 5 + 0x52dce729;
            h2 ^= ulong.RotateLeft(k2 * c2, 33) * c1; h2 = (ulong.RotateLeft(h2, 31) + h1) * 5 + 0x38495ab5;
        }
        ulong t1 = 0, t2 = 0;
        for (int i = blocks * 16, n = 0; i < data.Length; i++, n++) if (n < 8) t1 |= (ulong)data[i] << 8 * n; else t2 |= (ulong)data[i] << 8 * (n - 8);
        h2 ^= ulong.RotateLeft(t2 * c2, 33) * c1; h1 ^= ulong.RotateLeft(t1 * c1, 31) * c2;
        h1 ^= (ulong)data.Length; h2 ^= (ulong)data.Length;
        h1 += h2; h2 += h1; h1 = Mix(h1); h2 = Mix(h2);
        return h1 + h2;
    }

    public enum What { Nothing, Device, ShortForm }

    /// <summary>What a device announces: either everything, or only that there is something to read. Data comes from strangers.</summary>
    public static (What Kind, string EndpointId, byte[] Info, byte[] Mac) Read(ReadOnlySpan<byte> d)
    {
        (What, string, byte[], byte[]) nothing = (What.Nothing, "", Array.Empty<byte>(), Array.Empty<byte>());
        if (d.Length < 9 || d[0] >> 5 != 2) return nothing;
        bool fast = (d[0] & 2) != 0;
        ReadOnlySpan<byte> inner;
        if (fast)
        {
            int n = d[1];
            if (n < 6 || d.Length < 2 + n) return IsShortForm(d) ? (What.ShortForm, "", nothing.Item3, nothing.Item4) : nothing;
            inner = d.Slice(2, n);
        }
        else
        {
            uint n = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
            if (!d.Slice(1, 3).SequenceEqual(ServiceHash) || n > 512 || d.Length < 8 + n) return IsShortForm(d) ? (What.ShortForm, "", nothing.Item3, nothing.Item4) : nothing;
            inner = d.Slice(8, (int)n);
        }
        int at = fast ? 1 : 4;
        if (inner.Length < at + 5 || inner[0] >> 5 != 1 || !fast && !inner.Slice(1, 3).SequenceEqual(ServiceHash)) return nothing;
        string id = Encoding.ASCII.GetString(inner.Slice(at, 4));
        int length = inner[at + 4];
        if (!id.All(char.IsAsciiLetterOrDigit) || inner.Length < at + 5 + length) return nothing;
        byte[] info = inner.Slice(at + 5, length).ToArray();
        byte[] mac = !fast && inner.Length >= at + 11 + length ? inner.Slice(at + 5 + length, 6).ToArray() : Array.Empty<byte>();
        return (What.Device, id, info, mac.Any(b => b != 0) ? mac : Array.Empty<byte>());
    }

    private static bool IsShortForm(ReadOnlySpan<byte> d) =>
        d.Length is 15 or 17 && (d[0] & 0x0F) > 0 && FilterHas(d.Slice(1, 10), Encoding.ASCII.GetBytes(ServiceName));

    public static string MacText(byte[] mac) => string.Join(':', mac.Select(b => b.ToString("X2")));
}

/// <summary>Moves a running transfer from Bluetooth to Wi-Fi. Either side may be the one that opens the faster way.</summary>
internal static class Upgrade
{
    // Mediums, and events of the negotiation
    public const int Bluetooth = 2, Hotspot = 3, Lan = 5;
    public const int PathAvailable = 1, LastWrite = 2, SafeToClose = 3, Introduction = 4, Failure = 5, IntroductionAck = 6;
    /// <summary>Below this the change would take longer than the transfer.</summary>
    public const long WorthIt = 1_000_000;

    private static PbWriter Message(int kind) => new PbWriter().Int(1, kind);
    private static byte[] Frame(PbWriter m) => new PbWriter().Int(1, 1).Message(2, new PbWriter().Int(1, Frames.BandwidthUpgrade).Message(5, m)).ToArray();

    public static byte[] Plain(int kind) => Frame(Message(kind));
    public static byte[] Offer(DirectLink link, int port) => Frame(Message(PathAvailable).Message(2, new PbWriter().Int(1, Hotspot)
        .Message(2, new PbWriter().Text(1, link.Ssid).Text(2, link.Password).Int(3, port).Text(4, link.Address.ToString()).Int(5, -1)).Int(7, 0).Int(9, 1)));
    public static byte[] Offer(IPAddress address, int port) => Frame(Message(PathAvailable).Message(2, new PbWriter().Int(1, Lan)
        .Message(3, new PbWriter().Bytes(1, address.GetAddressBytes()).Int(2, port)).Int(7, 0).Int(9, 1)));
    public static byte[] Introduce(string endpointId) => Frame(Message(Introduction).Message(3, new PbWriter().Text(1, endpointId).Int(2, 0).Text(3, endpointId)));
    public static byte[] Acknowledge() => Frame(Message(IntroductionAck).Message(4, new PbWriter()));
    public static byte[] Failed(int medium) => Frame(Message(Failure).Message(2, new PbWriter().Int(1, medium)));

    /// <summary>The negotiation message in a frame, or null.</summary>
    public static PbMessage? Of(PbMessage frame) => frame.Message(2) is { } v1 && v1.Int(1) == Frames.BandwidthUpgrade ? v1.Message(5) : null;
}
