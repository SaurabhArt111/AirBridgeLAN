using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AirBridge.Core.Discovery;

/// <summary>
/// Serverless peer discovery. Every 2 s each PC announces itself with a tiny JSON datagram to the subnet-directed
/// broadcast, 255.255.255.255 and the multicast group 239.255.77.77 - on EVERY connected IPv4 interface - and listens on
/// the same UDP port. No internet, no DNS, no mDNS responder needed. Peers disappear 9 s after their last announce.
/// </summary>
public sealed class PeerDiscoveryService : IAsyncDisposable
{
    private const string Magic = "ABLAN1";
    private static readonly IPAddress Group = IPAddress.Parse("239.255.77.77");
    private static readonly TimeSpan AnnounceEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PeerTtl = TimeSpan.FromSeconds(9);
    private const int MaxPeers = 64;

    private sealed class Announce
    {
        public string Magic { get; set; } = "";
        public int V { get; set; } = 1;
        public string Type { get; set; } = "announce";   // announce | bye
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Os { get; set; } = "";
        public int Port { get; set; }
        public string Link { get; set; } = "";
        public string Mac { get; set; } = "";
        public string Fp { get; set; } = "";
    }

    private readonly DeviceIdentity _self;
    private readonly AuditDatabase _audit;
    private readonly Dictionary<string, Peer> _peers = new();
    private readonly object _lock = new();
    private readonly Dictionary<IPAddress, Socket> _senders = new();
    private readonly HashSet<IPAddress> _joined = new();

    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Task? _rxTask, _txTask;
    private int _discoveryPort, _transferPort;
    private string _fingerprint = "";
    private string? _adapterId;

    public event Action? PeersChanged;
    public bool IsRunning => _cts is { IsCancellationRequested: false };

    public PeerDiscoveryService(DeviceIdentity self, AuditDatabase audit)
    {
        _self = self; _audit = audit;
    }

    private readonly HashSet<IPAddress> _probed = new();

    /// <summary>For networks that block broadcasts: announce to this address directly from now on. The other PC answers the same way.</summary>
    public void Probe(IPAddress address)
    {
        if (!IsRunning || address.AddressFamily != AddressFamily.InterNetwork) return;
        lock (_sendLock) { if (_probed.Count < 16) _probed.Add(address); }
        try { SendToAll("announce"); } catch (SocketException) { }
    }

    public IReadOnlyList<Peer> Peers
    {
        get
        {
            lock (_lock)
                return _peers.Values.Select(p => new Peer
                {
                    DeviceId = p.DeviceId, Name = p.Name, Os = p.Os, Address = p.Address, Port = p.Port,
                    LinkDescription = p.LinkDescription, Mac = p.Mac, Fingerprint = p.Fingerprint,
                    LastSeenUtc = p.LastSeenUtc, FirstSeenUtc = p.FirstSeenUtc,
                }).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <param name="adapterId">Announce only on this adapter (null = all). The firewall is open for this adapter's subnet only, so
    /// announcing another address (say Wi-Fi while the cable is active) would make the other PC connect to a closed door.</param>
    public void Start(int discoveryPort, int transferPort, string certificateFingerprint, string? adapterId = null)
    {
        if (IsRunning) return;
        _adapterId = adapterId;
        _discoveryPort = discoveryPort; _transferPort = transferPort; _fingerprint = certificateFingerprint;
        _cts = new CancellationTokenSource();

        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try { if (OperatingSystem.IsWindows()) s.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch { }
        s.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
        _listener = s;

        var ct = _cts.Token;
        _rxTask = Task.Run(() => ReceiveLoop(s, ct));
        _txTask = Task.Run(() => AnnounceLoop(ct));
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts == null) return;
        try { SendToAll("bye"); } catch { }
        cts.Cancel();
        try { _listener?.Dispose(); } catch { }
        try { if (_rxTask != null) await _rxTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        try { if (_txTask != null) await _txTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        lock (_sendLock)
        {
            foreach (var s in _senders.Values) try { s.Dispose(); } catch { }
            _senders.Clear(); _joined.Clear(); _probed.Clear();
        }
        _listener = null; _cts = null;
        lock (_lock) _peers.Clear();
        PeersChanged?.Invoke();
        cts.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    // ------------------------------------------------------------------------------------------ transmit

    private async Task AnnounceLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(AnnounceEvery);
        do
        {
            try
            {
                SendToAll("announce");
                ExpirePeers();
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* interface flapped - try again next tick */ }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private IEnumerable<(NetworkInterface nic, UnicastIPAddressInformation addr)> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                        && n.Supports(NetworkInterfaceComponent.IPv4))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask != null)
                .Select(a => (n, a)));

    private readonly object _sendLock = new();

    private void SendToAll(string type)
    {
        lock (_sendLock) SendToAllLocked(type);
    }

    private void SendToAllLocked(string type)
    {
        var current = LocalAddresses().ToList();
        if (_adapterId != null && current.Any(c => c.nic.Id == _adapterId)) current.RemoveAll(c => c.nic.Id != _adapterId);

        // Join the multicast group on every interface (and forget interfaces that vanished).
        foreach (var (_, addr) in current)
        {
            if (_joined.Add(addr.Address))
            {
                try { _listener?.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, addr.Address)); }
                catch (SocketException) { /* interface does not support multicast; broadcast still works */ }
            }
        }
        _joined.RemoveWhere(j => current.All(c => !c.addr.Address.Equals(j)));
        foreach (var gone in _senders.Keys.Where(k => current.All(c => !c.addr.Address.Equals(k))).ToList())
        {
            try { _senders[gone].Dispose(); } catch { }
            _senders.Remove(gone);
        }

        // Known peers are also addressed directly: some networks and Wi-Fi drivers lose broadcasts.
        List<IPAddress> direct;
        lock (_lock) direct = _peers.Values.Select(p => p.Address).Concat(_probed).Distinct().ToList();

        foreach (var (nic, addr) in current)
        {
            if (!_senders.TryGetValue(addr.Address, out var sock))
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
                try
                {
                    sock.Bind(new IPEndPoint(addr.Address, 0));
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, addr.Address.GetAddressBytes());
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
                }
                catch { sock.Dispose(); continue; }
                _senders[addr.Address] = sock;
            }

            var msg = new Announce
            {
                Magic = Magic, Type = type, Id = _self.Id, Name = _self.Name, Os = _self.Os, Port = _transferPort,
                Link = LinkInfo.Describe(nic), Mac = LinkInfo.FormatMac(nic.GetPhysicalAddress()), Fp = _fingerprint,
            };
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(msg);
            foreach (var target in new[]
            {
                IPv4Util.DirectedBroadcast(addr.Address, addr.IPv4Mask), IPAddress.Broadcast, Group
            }.Concat(direct.Where(d => IPv4Util.Network(d, addr.IPv4Mask).Equals(IPv4Util.Network(addr.Address, addr.IPv4Mask)))).Distinct())
            {
                try { sock.SendTo(data, new IPEndPoint(target, _discoveryPort)); }
                catch (SocketException) { /* network unreachable on this NIC right now */ }
            }
        }
    }

    // ------------------------------------------------------------------------------------------ receive

    private async Task ReceiveLoop(Socket s, CancellationToken ct)
    {
        var buf = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await s.ReceiveFromAsync(buf.AsMemory(), SocketFlags.None, any, ct).ConfigureAwait(false);
                if (r.ReceivedBytes is > 0 and < 1500 && r.RemoteEndPoint is IPEndPoint ep)
                    Handle(buf.AsSpan(0, r.ReceivedBytes), ep.Address);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (!ct.IsCancellationRequested) { await Task.Delay(200, CancellationToken.None).ConfigureAwait(false); }
        }
    }

    private void Handle(ReadOnlySpan<byte> data, IPAddress source)
    {
        Announce? a;
        try { a = JsonSerializer.Deserialize<Announce>(data); } catch { return; }          // untrusted input: never throw
        if (a == null || a.Magic != Magic || a.V != 1 || string.IsNullOrEmpty(a.Id) || a.Id.Length > 64) return;
        if (a.Id == _self.Id) return;                                                        // our own broadcast
        if (source.AddressFamily != AddressFamily.InterNetwork || LocalAddresses().Any(l => l.addr.Address.Equals(source))) return;

        if (a.Type == "bye")
        {
            bool removed;
            lock (_lock) removed = _peers.Remove(a.Id);
            if (removed) PeersChanged?.Invoke();
            return;
        }
        if (a.Type != "announce" || a.Port is < 1024 or > 65535 || a.Fp.Length != 64) return;

        bool isNew = false, changed = false;
        Peer peer;
        lock (_lock)
        {
            if (!_peers.TryGetValue(a.Id, out var existing))
            {
                if (_peers.Count >= MaxPeers) return;
                existing = new Peer { DeviceId = a.Id, FirstSeenUtc = DateTime.UtcNow };
                _peers[a.Id] = existing;
                isNew = true;
            }
            peer = existing;
            string name = Trim(a.Name, 64), os = Trim(a.Os, 64), link = Trim(a.Link, 48);
            changed = isNew || peer.Name != name || peer.Os != os || !peer.Address.Equals(source) || peer.Port != a.Port ||
                      peer.LinkDescription != link || peer.Fingerprint != a.Fp;
            peer.Name = name; peer.Os = os; peer.Address = source; peer.Port = a.Port; peer.LinkDescription = link;
            peer.Fingerprint = a.Fp; peer.LastSeenUtc = DateTime.UtcNow;
            peer.Mac ??= Trim(a.Mac, 24);
        }

        if (isNew)
        {
            _ = Task.Run(() =>
            {
                string? mac = ArpHelper.TryResolveMac(source) ?? peer.Mac;      // ARP is what the wire really says
                lock (_lock) peer.Mac = mac;
                _audit.UpsertPeer(new PeerRecord { DeviceId = peer.DeviceId, Hostname = peer.Name, Ip = source.ToString(), Mac = mac, Os = peer.Os, Fingerprint = peer.Fingerprint });
                _audit.Log(new AuditEntry
                {
                    Category = AuditCategory.Peer, Action = "PeerDiscovered", Summary = $"{peer.Name} appeared at {source} ({peer.LinkDescription})",
                    PeerName = peer.Name, PeerIp = source.ToString(), PeerMac = mac, PeerDeviceId = peer.DeviceId,
                });
                PeersChanged?.Invoke();
            });
        }
        if (changed) PeersChanged?.Invoke();
    }

    private void ExpirePeers()
    {
        bool removed;
        lock (_lock)
        {
            var cutoff = DateTime.UtcNow - PeerTtl;
            var stale = _peers.Where(kv => kv.Value.LastSeenUtc < cutoff).Select(kv => kv.Key).ToList();
            foreach (var k in stale) _peers.Remove(k);
            removed = stale.Count > 0;
        }
        if (removed) PeersChanged?.Invoke();
    }

    private static string Trim(string? s, int max)
    {
        s ??= "";
        s = new string(s.Where(c => !char.IsControl(c)).ToArray());
        return s.Length <= max ? s : s[..max];
    }
}
