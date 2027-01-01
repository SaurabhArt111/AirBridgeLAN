using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Core.QuickShare;

/// <summary>Builds the messages; the numbers are the field numbers of Google's published .proto files.</summary>
internal static class Frames
{
    // V1Frame types of the connection layer
    public const int ConnectionRequest = 1, ConnectionResponse = 2, PayloadTransfer = 3, BandwidthUpgrade = 4, KeepAlive = 5, Disconnection = 6;
    // V1Frame types of the sharing layer
    public const int Introduction = 1, Response = 2, PairedKeyEncryption = 3, PairedKeyResult = 4, Cancel = 6;
    public const int Accept = 1, Reject = 2, NoSpace = 3, Unsupported = 4, TimedOut = 5;
    public const int BytesPayload = 1, FilePayload = 2;

    private static byte[] Offline(int type, int field, PbWriter body) => new PbWriter().Int(1, 1).Message(2, new PbWriter().Int(1, type).Message(field, body)).ToArray();
    private static byte[] Sharing(int type, int field, PbWriter body) => new PbWriter().Int(1, 1).Message(2, new PbWriter().Int(1, type).Message(field, body)).ToArray();

    /// <param name="bluetooth">Connected over Bluetooth: the other side may open a faster Wi-Fi for the rest.</param>
    public static byte[] Request(string endpointId, string name, byte[] info, bool bluetooth = false)
    {
        var w = new PbWriter().Text(1, endpointId).Text(2, name);
        if (bluetooth) w.Int(5, Upgrade.Bluetooth).Int(5, Upgrade.Hotspot); else w.Int(5, Upgrade.Lan);
        return Offline(ConnectionRequest, 2, w.Bytes(6, info).Int(8, 10_000).Int(9, 30_000));
    }

    public static byte[] Connected() => Offline(ConnectionResponse, 3, new PbWriter().Int(1, 0).Int(3, 1).Message(4, new PbWriter().Int(1, 3 /* WINDOWS */)));
    public static byte[] Alive(bool ack) => Offline(KeepAlive, 6, new PbWriter().Int(1, ack ? 1 : 0));
    public static byte[] Bye() => Offline(Disconnection, 7, new PbWriter());

    public static byte[] Payload(long id, int type, long total, long offset, ReadOnlySpan<byte> body, bool last, string? fileName = null)
    {
        var header = new PbWriter().Int(1, id).Int(2, type).Int(3, total);
        if (fileName != null) header.Text(5, fileName);
        var chunk = new PbWriter().Int(1, last ? 1 : 0).Int(2, offset);
        if (body.Length > 0) chunk.Bytes(3, body);
        return Offline(PayloadTransfer, 4, new PbWriter().Int(1, 1 /* DATA */).Message(2, header).Message(3, chunk));
    }

    // Both would need Google account keys; random data means "no account", as other implementations do.
    public static byte[] PairedKey() => Sharing(PairedKeyEncryption, 4, new PbWriter().Bytes(1, RandomNumberGenerator.GetBytes(72)).Bytes(2, RandomNumberGenerator.GetBytes(6)));
    public static byte[] PairedResult() => Sharing(PairedKeyResult, 5, new PbWriter().Int(1, 3 /* UNABLE */));
    public static byte[] Answer(int status) => Sharing(Response, 3, new PbWriter().Int(1, status));
    public static byte[] Cancelled() => new PbWriter().Int(1, 1).Message(2, new PbWriter().Int(1, Cancel)).ToArray();
    public static byte[] Introduce(PbWriter introduction) => Sharing(Introduction, 2, introduction);

    // ------------------------------------------------------------------------------------ "endpoint info": device type and name

    public static byte[] EndpointInfo(string name)
    {
        byte[] n = Encoding.UTF8.GetBytes(name);
        if (n.Length > 60) n = Encoding.UTF8.GetBytes(name[..Math.Min(name.Length, 15)]);
        var r = new byte[18 + n.Length];
        r[0] = 3 << 1;                                       // version 0, visible, laptop
        RandomNumberGenerator.Fill(r.AsSpan(1, 16));
        r[17] = (byte)n.Length;
        n.CopyTo(r, 18);
        return r;
    }

    /// <summary>Null name = the device hides it.</summary>
    public static (string? Name, string Type) ReadEndpointInfo(byte[] info)
    {
        if (info.Length < 1) return (null, "");
        string type = (info[0] >> 1 & 7) switch { 1 or 5 => "Android phone", 2 => "Android tablet", 3 => "Computer", 4 => "Car", 6 => "Headset", _ => "Quick Share" };
        if ((info[0] & 0x10) != 0 || info.Length < 18 || info.Length < 18 + info[17]) return (null, type);
        string name = new string(Encoding.UTF8.GetString(info, 18, info[17]).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return (name.Length > 0 ? name : null, type);
    }

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        try { return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4)); } catch (FormatException) { return Array.Empty<byte>(); }
    }
}
