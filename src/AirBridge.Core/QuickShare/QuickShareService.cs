using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace AirBridge.Core.QuickShare;

/// <summary>
/// Android's built-in Quick Share (formerly Nearby Share) over the local network, both directions, no app and no account needed.
/// Written from the public protocol description. Runs only while Transfer Mode is active.
/// </summary>
public sealed class QuickShareService : IAsyncDisposable
{
    private const string ServiceType = "_FC9F5ED42C8A._tcp";

    internal SettingsStore Settings { get; }
    internal FileTransferService Transfer { get; }
    private readonly DeviceIdentity _self;
    private readonly AuditDatabase _audit;
    private readonly Dictionary<IPAddress, MulticastDns> _dns = new();       // one per network
    private IPAddress? _only;
    private int _port;
    private string _instance = "", _txt = "";
    private Timer? _networks;
    private readonly SemaphoreSlim _slots = new(8, 8);
    private readonly object _lock = new();
    private readonly HashSet<string> _announced = new();
    private readonly List<QuickShareReceive> _incoming = new();
    private TcpListener? _tcp;
    private CancellationTokenSource? _cts;

    internal string EndpointId { get; private set; } = "";
    internal byte[] EndpointInfo { get; private set; } = Array.Empty<byte>();
    internal string Name => _self.Name;

    public event Action? PeersChanged;
    public bool IsRunning => _cts is { IsCancellationRequested: false };

    public QuickShareService(SettingsStore settings, AuditDatabase audit, DeviceIdentity self, FileTransferService transfer)
    {
        Settings = settings; _audit = audit; _self = self; Transfer = transfer;
        transfer.QuickShare = this;
    }

    /// <param name="only">Work on this address only (tests); null = on all networks of this PC.</param>
    public void Start(int port, IPAddress? only = null)
    {
        if (IsRunning) return;
        _only = only; _port = port;
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        EndpointId = RandomNumberGenerator.GetString(letters, 4);                    // new every time: no tracking
        EndpointInfo = Frames.EndpointInfo(_self.Name);
        var tcp = new TcpListener(only ?? IPAddress.Any, port);
        tcp.Start(8);
        {
            byte[] name = { 0x23, (byte)EndpointId[0], (byte)EndpointId[1], (byte)EndpointId[2], (byte)EndpointId[3], 0xFC, 0x9F, 0x5E, 0, 0 };
            _instance = Frames.Base64Url(name); _txt = "n=" + Frames.Base64Url(EndpointInfo);
        }
        _tcp = tcp;
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptAsync(tcp, cts.Token));
        JoinNetworks();
        _networks = new Timer(_ => JoinNetworks(), null, 10_000, 10_000);
    }

    /// <summary>Announces this PC in every network it is in, also in those that appear later.</summary>
    private void JoinNetworks()
    {
        lock (_dns)
        {
            if (!IsRunning) return;
            var now = LocalNet.Use(_only);
            foreach (var gone in _dns.Keys.Where(k => !now.Contains(k)).ToList()) { _dns[gone].Stop(); _dns.Remove(gone); }
            foreach (var a in now.Where(a => !_dns.ContainsKey(a)))
            {
                var dns = new MulticastDns(ServiceType);
                dns.Changed += () => PeersChanged?.Invoke();
                try { dns.Start(a, _instance, _port, _txt); _dns[a] = dns; }
                catch (SocketException ex) { if (_failed.Add(a)) _audit.Log(AuditCategory.System, "QuickShareDiscovery", $"Android phones cannot be found through {a}: {ex.Message}", "Warning"); }
            }
        }
    }
    private readonly HashSet<IPAddress> _failed = new();

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts == null) return;
        _cts = null;
        _networks?.Dispose(); _networks = null;
        lock (_dns) { foreach (var d in _dns.Values) d.Stop(); _dns.Clear(); }
        List<QuickShareReceive> open; lock (_lock) { open = _incoming.ToList(); _announced.Clear(); }
        foreach (var r in open) r.Stop("Transfer Mode stopped.");
        cts.Cancel();
        try { _tcp?.Stop(); } catch (SocketException) { }
        _tcp = null;
        PeersChanged?.Invoke();
        await Task.Delay(100).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public IReadOnlyList<Peer> Peers
    {
        get
        {
            var list = new List<Peer>();
            if (!IsRunning) return list;
            List<MdnsService> found; lock (_dns) found = _dns.Values.SelectMany(d => d.Services).DistinctBy(s => s.Address + ":" + s.Port).ToList();
            foreach (var s in found)
            {
                var id = Frames.FromBase64Url(s.Instance);
                if (id.Length < 8 || id[0] != 0x23 || s.Port is < 1 or > 65535 || !s.Txt.TryGetValue("n", out var n)) continue;
                var (name, type) = Frames.ReadEndpointInfo(Frames.FromBase64Url(n));
                if (name == null) continue;                                         // hidden devices would refuse us anyway
                list.Add(new Peer
                {
                    Kind = PeerKind.QuickShare, DeviceId = "qs:" + s.Address + ":" + name, Name = name, Os = type, DeviceType = type.StartsWith("Android", StringComparison.Ordinal) ? "mobile" : "desktop",
                    Address = s.Address, Port = s.Port, LinkDescription = "Quick Share", LastSeenUtc = DateTime.UtcNow, FirstSeenUtc = DateTime.UtcNow,
                });
            }
            foreach (var p in list)
            {
                bool isNew; lock (_lock) isNew = _announced.Add(p.DeviceId);
                if (isNew) _audit.Log(new AuditEntry { Category = AuditCategory.Peer, Action = "PeerDiscovered", Summary = $"{p.Name} appeared at {p.Address} (Quick Share, {p.Os})", PeerName = p.Name, PeerIp = p.Address.ToString(), PeerDeviceId = p.DeviceId });
            }
            return list;
        }
    }

    private async Task AcceptAsync(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tcp = await l.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    if (!_slots.Wait(0, CancellationToken.None)) { tcp.Dispose(); return; }
                    var r = new QuickShareReceive(this, tcp);
                    lock (_lock) _incoming.Add(r);
                    try { await r.RunAsync(ct).ConfigureAwait(false); }
                    finally { lock (_lock) _incoming.Remove(r); _slots.Release(); }
                }, CancellationToken.None);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { break; }
            catch (SocketException) { try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
        }
    }

    internal TransferJob Send(PeerEndpoint peer, IReadOnlyList<string> paths) => new QuickShareSend(this, peer, paths, null).Start();
    internal TransferJob SendText(PeerEndpoint peer, string text) => new QuickShareSend(this, peer, Array.Empty<string>(), text).Start();
}

/// <summary>Reads the connection layer: answers keep-alives, puts messages together, hands file data on.</summary>
internal sealed class PayloadReader
{
    private const int MaxMessage = 4 * 1024 * 1024;
    private readonly SecureChannel _channel;
    private readonly Dictionary<long, MemoryStream> _messages = new();

    public PayloadReader(SecureChannel channel) => _channel = channel;

    /// <summary>(payload id, offset, data, is last) of a file.</summary>
    public Func<long, long, ReadOnlyMemory<byte>, bool, Task>? FileData { get; set; }

    /// <summary>The next complete small message; null when the other side said goodbye.</summary>
    public async Task<(long Id, byte[] Data)?> NextAsync(CancellationToken ct)
    {
        while (true)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            PbMessage frame;
            try { frame = await _channel.ReceiveAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The other device does not answer any more."); }
            var v1 = frame.Message(2);
            switch (v1?.Int(1))
            {
                case Frames.KeepAlive:
                    if (v1.Message(6)?.Int(1) != 1) await _channel.SendAsync(Frames.Alive(ack: true), ct).ConfigureAwait(false);
                    break;
                case Frames.Disconnection: return null;
                case Frames.PayloadTransfer:
                    var t = v1.Message(4);
                    var header = t?.Message(2); var chunk = t?.Message(3);
                    if (t?.Int(1) == 2)                                  // control message
                    {
                        long what = t.Message(4)?.Int(1) ?? 0;            // 1 = error, 2 = cancelled; 3 is only a receipt
                        if (what is 1 or 2) throw new IOException(what == 1 ? "The other device reported an error." : "Cancelled by the other device.");
                        break;
                    }
                    if (t?.Int(1) != 1) break;                           // receipts of newer versions
                    if (header == null || chunk == null) break;
                    long id = header.Int(1); bool last = (chunk.Int(1) & 1) != 0;
                    var body = chunk.Data(3) ?? ReadOnlyMemory<byte>.Empty;
                    if (header.Int(2) == Frames.FilePayload) { if (FileData != null) await FileData(id, chunk.Int(2), body, last).ConfigureAwait(false); break; }
                    if (header.Int(2) != Frames.BytesPayload) break;
                    if (!_messages.TryGetValue(id, out var m)) { if (_messages.Count >= 16) throw new InvalidDataException("Too many messages."); _messages[id] = m = new MemoryStream(); }
                    if (m.Length + body.Length > MaxMessage) throw new InvalidDataException("Message too long.");
                    if (chunk.Int(2) != m.Length) throw new InvalidDataException("Message out of order.");
                    m.Write(body.Span);
                    if (last) { _messages.Remove(id); return (id, m.ToArray()); }
                    break;
            }
        }
    }

    /// <summary>Sends a small message the way Android does: the data first, then an empty "that was all".</summary>
    public async Task SendAsync(byte[] message, CancellationToken ct, long? id = null)
    {
        long payload = id ?? NewId();
        await _channel.SendAsync(Frames.Payload(payload, Frames.BytesPayload, message.Length, 0, message, last: false), ct).ConfigureAwait(false);
        await _channel.SendAsync(Frames.Payload(payload, Frames.BytesPayload, message.Length, message.Length, default, last: true), ct).ConfigureAwait(false);
    }

    public static long NewId() => BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & long.MaxValue;

    /// <summary>Android ends a connection without a sign of life every 10 seconds.</summary>
    public async Task KeepAliveAsync(CancellationToken ct)
    {
        try { while (true) { await Task.Delay(10_000, ct).ConfigureAwait(false); await _channel.SendAsync(Frames.Alive(ack: false), ct).ConfigureAwait(false); } }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }
    }
}
