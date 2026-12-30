using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AirBridge.Core.QuickShare;

/// <summary>What <see cref="MulticastDns"/> found.</summary>
internal sealed record MdnsService(string Instance, IPAddress Address, int Port, Dictionary<string, string> Txt);

/// <summary>
/// Announces one service and looks for others of the same type with multicast DNS, on one network adapter only. Windows has a responder
/// of its own; both can use port 5353 at the same time.
/// </summary>
internal sealed class MulticastDns
{
    private const int A = 1, PTR = 12, TXT = 16, SRV = 33, ANY = 255, Port = 5353;
    private const uint Ttl = 120;
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), Port);

    private readonly string _type;                           // "_x._tcp.local"
    private readonly string _host = "AirBridge-" + Guid.NewGuid().ToString("N")[..8] + ".local";
    private readonly object _lock = new();
    private readonly Dictionary<string, (IPAddress? Address, int Port, Dictionary<string, string>? Txt, DateTime Until)> _found = new(StringComparer.OrdinalIgnoreCase);
    private Socket? _socket;
    private IPAddress _local = IPAddress.None;
    private string _instance = "";
    private int _port;
    private string _txt = "";
    private CancellationTokenSource? _cts;

    public event Action? Changed;

    public MulticastDns(string type) => _type = type + ".local";

    public void Start(IPAddress local, string instance, int port, string txt)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try { if (OperatingSystem.IsWindows()) s.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch (SocketException) { }
            s.Bind(new IPEndPoint(IPAddress.Any, Port));
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group.Address, local));
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        }
        catch { s.Dispose(); throw; }
        _socket = s; _local = local; _instance = instance + "." + _type; _port = port; _txt = txt;
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(() => HearAsync(s, cts.Token));
        _ = Task.Run(() => TalkAsync(cts.Token));
    }

    public void Stop()
    {
        if (_cts == null) return;
        try { _socket?.SendTo(Answer(0), Group); } catch (SocketException) { }       // "I am gone"
        _cts.Cancel(); _cts = null;
        _socket?.Dispose(); _socket = null;
        lock (_lock) { _found.Clear(); }
    }

    /// <summary>Only complete entries (address and port known), without our own.</summary>
    public IReadOnlyList<MdnsService> Services
    {
        get
        {
            var now = DateTime.UtcNow;
            lock (_lock)
                return _found.Where(f => f.Value is { Address: not null, Txt: not null } v && v.Until > now)
                    .Select(f => new MdnsService(f.Key[..^(_type.Length + 1)], f.Value.Address!, f.Value.Port, f.Value.Txt!)).ToList();
        }
    }

    private async Task TalkAsync(CancellationToken ct)
    {
        try
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    if (_socket is not { } s) return;
                    if (i < 3 || i % 6 == 0) await s.SendToAsync(Answer(Ttl), SocketFlags.None, Group, ct).ConfigureAwait(false);
                    await s.SendToAsync(Question(), SocketFlags.None, Group, ct).ConfigureAwait(false);
                }
                catch (SocketException) { /* link is down for a moment */ }
                bool expired; var now = DateTime.UtcNow;
                lock (_lock) { expired = false; foreach (var k in _found.Where(f => f.Value.Until <= now).Select(f => f.Key).ToList()) { _found.Remove(k); expired = true; } }
                if (expired) Changed?.Invoke();
                await Task.Delay(i < 3 ? 1000 : 10_000, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task HearAsync(Socket s, CancellationToken ct)
    {
        var buf = new byte[9000];
        long lastAnswer = 0, lastDetail = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await s.ReceiveFromAsync(buf.AsMemory(), SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                var from = (IPEndPoint)r.RemoteEndPoint;
                bool asked, news;
                try { (asked, news) = Read(buf.AsSpan(0, r.ReceivedBytes), from.Address); } catch (InvalidDataException) { continue; }
                if (asked && Environment.TickCount64 - lastAnswer > 500)
                {
                    lastAnswer = Environment.TickCount64;
                    await s.SendToAsync(Answer(Ttl), SocketFlags.None, Group, ct).ConfigureAwait(false);
                    if (from.Port != Port) await s.SendToAsync(Answer(10), SocketFlags.None, from, ct).ConfigureAwait(false);     // simple resolvers
                }
                if (news) Changed?.Invoke();
                if (Unresolved().Count > 0 && Environment.TickCount64 - lastDetail > 1000) { lastDetail = Environment.TickCount64; await s.SendToAsync(Question(), SocketFlags.None, Group, ct).ConfigureAwait(false); }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { break; }
            catch (SocketException) { try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
        }
    }

    // ------------------------------------------------------------------------------------ messages

    private static void Name(MemoryStream m, string name)
    {
        // The instance name never contains a dot (it is base64url).
        foreach (var label in name.Split('.')) { byte[] b = Encoding.UTF8.GetBytes(label); m.WriteByte((byte)b.Length); m.Write(b); }
        m.WriteByte(0);
    }

    private static void U16(MemoryStream m, int v) { m.WriteByte((byte)(v >> 8)); m.WriteByte((byte)v); }

    /// <summary>Devices whose name we know, but not yet their port or details.</summary>
    private List<string> Unresolved() { lock (_lock) return _found.Where(f => f.Value.Address == null || f.Value.Txt == null).Select(f => f.Key).Take(10).ToList(); }

    private byte[] Question()
    {
        var m = new MemoryStream();
        var more = Unresolved();
        foreach (int v in new[] { 0, 0, 1 + more.Count * 2, 0, 0, 0 }) U16(m, v);
        Name(m, _type); U16(m, PTR); U16(m, 1);
        foreach (var name in more) foreach (int type in new[] { SRV, TXT }) { Name(m, name); U16(m, type); U16(m, 1); }
        return m.ToArray();
    }

    private byte[] Answer(uint ttl)
    {
        var m = new MemoryStream();
        foreach (int v in new[] { 0, 0x8400, 0, 4, 0, 0 }) U16(m, v);
        void Record(string name, int type, bool unique, Action<MemoryStream> data)
        {
            var d = new MemoryStream(); data(d);
            Name(m, name); U16(m, type); U16(m, unique ? 0x8001 : 1);
            U16(m, (int)(ttl >> 16)); U16(m, (int)(ttl & 0xFFFF)); U16(m, (int)d.Length);
            d.WriteTo(m);
        }
        Record(_type, PTR, false, d => Name(d, _instance));
        Record(_instance, SRV, true, d => { U16(d, 0); U16(d, 0); U16(d, _port); Name(d, _host); });
        Record(_instance, TXT, true, d => { byte[] t = Encoding.UTF8.GetBytes(_txt); d.WriteByte((byte)t.Length); d.Write(t); });
        Record(_host, A, true, d => d.Write(_local.GetAddressBytes()));
        return m.ToArray();
    }

    private (bool Asked, bool News) Read(ReadOnlySpan<byte> p, IPAddress from)
    {
        if (p.Length < 12) return default;
        int pos = 12, questions = U16(p, 4), records = U16(p, 6) + U16(p, 8) + U16(p, 10);
        bool asked = false, news = false;
        bool isAnswer = (p[2] & 0x80) != 0;
        if (questions + records > 300) return default;
        for (int i = 0; i < questions; i++)
        {
            string name = Name(p, ref pos); int type = U16(p, pos); pos += 4;
            if (!isAnswer && (Is(name, _type) && type is PTR or ANY || Is(name, _instance) && type is SRV or TXT or ANY || Is(name, _host) && type is A or ANY)) asked = true;
        }
        bool own = from.Equals(_local) || LocalNet.IsMine(from);
        if (!isAnswer || own) return (asked && !own, false);
        var until = DateTime.MinValue;
        for (int i = 0; i < records; i++)
        {
            string name = Name(p, ref pos);
            if (pos + 10 > p.Length) throw new InvalidDataException();
            int type = U16(p, pos); long ttl = (uint)(U16(p, pos + 4) << 16 | U16(p, pos + 6)); int len = U16(p, pos + 8); pos += 10;
            if (pos + len > p.Length) throw new InvalidDataException();
            var data = p.Slice(pos, len); int at = pos; pos += len;
            until = DateTime.UtcNow.AddSeconds(Math.Min(ttl, 4500));
            bool ours = name.EndsWith("." + _type, StringComparison.OrdinalIgnoreCase) && !Is(name, _instance);
            lock (_lock)
            {
                if (_found.Count > 100) _found.Clear();
                switch (type)
                {
                    case PTR when Is(name, _type) && ttl == 0: { int q = at; news |= _found.Remove(Name(p, ref q)); break; }
                    case PTR when Is(name, _type):
                    {
                        int q = at; string instance = Name(p, ref q);
                        if (instance.EndsWith("." + _type, StringComparison.OrdinalIgnoreCase) && !Is(instance, _instance)) _found.TryAdd(instance, (null, 0, null, until));
                        break;
                    }
                    case SRV when ours && len >= 7:
                    {
                        int port = U16(data, 4);
                        if (ttl == 0) { news |= _found.Remove(name); break; }
                        _found.TryGetValue(name, out var old);
                        // The address is the sender's own, whatever host name it gives: nobody can point us at a third device.
                        _found[name] = (from, port, old.Txt, until);
                        news |= !from.Equals(old.Address) || old.Port != port; break;
                    }
                    case TXT when ours && ttl > 0:
                    {
                        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int q = 0; q < len;)
                        {
                            int n = data[q++]; if (q + n > len) break;
                            string kv = Encoding.UTF8.GetString(data.Slice(q, n)); q += n;
                            int eq = kv.IndexOf('='); if (eq > 0) txt[kv[..eq]] = kv[(eq + 1)..];
                        }
                        _found.TryGetValue(name, out var old);
                        news |= old.Txt == null || old.Txt.Count != txt.Count || txt.Any(t => old.Txt.GetValueOrDefault(t.Key) != t.Value);
                        _found[name] = (old.Address, old.Port, txt, until); break;
                    }
                }
            }
        }
        return (false, news);
    }

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static int U16(ReadOnlySpan<byte> p, int pos) => pos + 2 <= p.Length ? BinaryPrimitives.ReadUInt16BigEndian(p[pos..]) : throw new InvalidDataException();

    private static string Name(ReadOnlySpan<byte> p, ref int pos)
    {
        var sb = new StringBuilder();
        int at = pos, jumps = 0; bool jumped = false;
        while (true)
        {
            if (at >= p.Length) throw new InvalidDataException();
            int n = p[at++];
            if (n == 0) break;
            if ((n & 0xC0) == 0xC0)
            {
                if (at >= p.Length || ++jumps > 20) throw new InvalidDataException();
                int target = (n & 0x3F) << 8 | p[at++];
                if (!jumped) pos = at;
                jumped = true; at = target; continue;
            }
            if (n > 63 || at + n > p.Length || sb.Length > 500) throw new InvalidDataException();
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(p.Slice(at, n))); at += n;
        }
        if (!jumped) pos = at;
        return sb.ToString();
    }
}
