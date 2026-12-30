using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AirBridge.Core.Discovery;

/// <summary>
/// Serverless peer discovery. Every 2 s each PC announces itself with a tiny JSON datagram to the subnet-directed
/// broadcast, 255.255.255.255 and the multicast group 239.255.77.77 - on EVERY connected IPv4 interface - and listens on
/// the same UDP port. While nobody is found it also asks every address of the small networks around it, because many routers
/// drop broadcasts between Wi-Fi devices. Each address of a PC is tested with a real connection before it is offered.
/// No internet, no DNS, no mDNS responder needed. Peers disappear 9 s after their last announce.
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
        /// <summary>Who the sender hears (first 8 characters of their ids). Missing in versions before 1.4.</summary>
        public List<string>? Sees { get; set; }
    }

    /// <summary>One way to a PC.</summary>
    private sealed class Route
    {
        public required IPAddress Address;
        public string Link = "";
        public DateTime Seen, Checked;
        public bool? Open;
        public bool Checking;
        public double Rank => (Open == false ? 0 : 1_000_000) + (Link.StartsWith("Wi-Fi", StringComparison.OrdinalIgnoreCase) ? 0 : 100_000) + Speed(Link) / 1e6;
        private static double Speed(string link)
        {
            var p = link.Split(' ');
            for (int i = 0; i + 1 < p.Length; i++)
                if (p[i + 1] is "Gbps" or "Mbps" && double.TryParse(p[i], System.Globalization.CultureInfo.InvariantCulture, out double v)) return Math.Min(v * (p[i + 1] == "Gbps" ? 1000 : 1), 99_000) * 1e6;
            return 0;
        }
    }
    private readonly Dictionary<string, List<Route>> _routes = new();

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
                    LastSeenUtc = p.LastSeenUtc, FirstSeenUtc = p.FirstSeenUtc, OtherAddresses = p.OtherAddresses, Reachable = p.Reachable, HearsUs = p.HearsUs,
                }).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <param name="adapterId">Announce only on this adapter (null = all).</param>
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
        lock (_lock) { _peers.Clear(); _routes.Clear(); }
        PeersChanged?.Invoke();
        cts.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    // ------------------------------------------------------------------------------------------ transmit

    private volatile bool _quiet, _searchNow;
    /// <summary>Nobody is looking at the app: still found and still listening, but it does not go through all neighbours again and again.</summary>
    public bool Quiet { get => _quiet; set { if (_quiet && !value) _searchNow = true; _quiet = value; } }

    private async Task AnnounceLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(AnnounceEvery);
        int tick = -1;
        do
        {
            try
            {
                tick++;
                // Nobody yet? Ask every neighbour directly: after 4 seconds, after 14, then twice a minute.
                bool alone; lock (_lock) alone = _peers.Count == 0;
                bool now = _searchNow; _searchNow = false;
                SendToAll("announce", everybody: alone && (now || tick is 2 or 7 || tick % (_quiet ? 300 : 15) == 14));
                ExpirePeers();
                CheckRoutes();
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* interface flapped - try again next tick */ }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private IEnumerable<(NetworkInterface nic, UnicastIPAddressInformation addr)> LocalAddresses() =>
        LocalNet.Addresses().Select(a => (a.Nic, a.Nic.GetIPProperties().UnicastAddresses.FirstOrDefault(u => u.Address.Equals(a.Address))!)).Where(a => a.Item2 != null);

    private readonly object _sendLock = new();

    private void SendToAll(string type, bool everybody = false)
    {
        lock (_sendLock) SendToAllLocked(type, everybody);
    }

    private void SendToAllLocked(string type, bool everybody)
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
        List<string> sees;
        lock (_lock) { direct = _routes.Values.SelectMany(r => r).Select(r => r.Address).Concat(_probed).Distinct().ToList(); sees = _peers.Keys.Take(24).Select(Short).ToList(); }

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
                Link = LinkInfo.Describe(nic), Mac = LinkInfo.FormatMac(nic.GetPhysicalAddress()), Fp = _fingerprint, Sees = sees,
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
            if (everybody && LocalNet.Addresses().FirstOrDefault(a => a.Address.Equals(addr.Address)) is { } here)
                foreach (var neighbour in LocalNet.Neighbours(here))
                    try { sock.SendTo(data, new IPEndPoint(neighbour, _discoveryPort)); } catch (SocketException) { }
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
            lock (_lock) { removed = _routes.TryGetValue(a.Id, out var r) && r.Any(x => x.Address.Equals(source)) && _peers.Remove(a.Id); if (removed) _routes.Remove(a.Id); }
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
            // Somebody else claims the id of a PC that is here: the first one counts until it has been silent for a while.
            if (!isNew && !string.Equals(peer.Fingerprint, a.Fp, StringComparison.OrdinalIgnoreCase)) return;
            string name = Trim(a.Name, 64), os = Trim(a.Os, 64), link = Trim(a.Link, 48);
            if (!_routes.TryGetValue(a.Id, out var routes)) _routes[a.Id] = routes = new();
            var route = routes.FirstOrDefault(r => r.Address.Equals(source));
            if (route == null)
            {
                if (routes.Count >= 6) return;
                routes.Add(route = new Route { Address = source });
            }
            route.Link = link; route.Seen = DateTime.UtcNow;
            // It lists whom it hears. Give it a few seconds before believing that we are not on the list.
            bool? hears = a.Sees == null ? null : a.Sees.Contains(Short(_self.Id)) ? true : DateTime.UtcNow - peer.FirstSeenUtc > TimeSpan.FromSeconds(12) ? false : peer.HearsUs;
            changed = isNew || peer.Name != name || peer.Os != os || peer.Port != a.Port || peer.Fingerprint != a.Fp || peer.HearsUs != hears;
            peer.Name = name; peer.Os = os; peer.Port = a.Port; peer.HearsUs = hears;
            changed |= Choose(peer, routes);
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
        bool removed, lost = false;
        lock (_lock)
        {
            var cutoff = DateTime.UtcNow - PeerTtl;
            foreach (var (id, routes) in _routes)
                if (routes.RemoveAll(r => r.Seen < cutoff) > 0 && routes.Count > 0 && _peers.TryGetValue(id, out var p)) lost |= Choose(p, routes);
            var stale = _peers.Where(kv => kv.Value.LastSeenUtc < cutoff).Select(kv => kv.Key).ToList();
            foreach (var k in stale) { _peers.Remove(k); _routes.Remove(k); }
            removed = stale.Count > 0 || lost;
        }
        if (removed) PeersChanged?.Invoke();
    }

    // ------------------------------------------------------------------------------------------ which way works

    private static string Short(string id) => id.Length <= 8 ? id : id[..8];

    /// <summary>Best address first: one that accepts connections, a cable before Wi-Fi, the faster link. Call inside the lock.</summary>
    private static bool Choose(Peer peer, List<Route> routes)
    {
        var order = routes.OrderByDescending(r => r.Rank).ToList();
        var others = order.Skip(1).Select(r => r.Address).ToList();
        bool? open = order.Any(r => r.Open == true) ? true : order.All(r => r.Open == false) ? false : null;
        bool changed = !peer.Address.Equals(order[0].Address) || peer.LinkDescription != order[0].Link || peer.Reachable != open || !peer.OtherAddresses.SequenceEqual(others);
        peer.Address = order[0].Address; peer.LinkDescription = order[0].Link; peer.Reachable = open; peer.OtherAddresses = others;
        return changed;
    }

    /// <summary>
    /// Seeing a PC does not mean that it can be reached: its firewall may let announcements out but no connection in. Find out before
    /// somebody waits for a transfer that cannot start.
    /// </summary>
    private void CheckRoutes()
    {
        var due = new List<(Peer Peer, Route Route, int Port)>();
        lock (_lock)
            foreach (var (id, routes) in _routes)
                if (_peers.TryGetValue(id, out var p))
                    foreach (var r in routes.Where(r => !r.Checking && DateTime.UtcNow - r.Checked > TimeSpan.FromSeconds(r.Open == true ? 60 : 8)))
                    { r.Checking = true; due.Add((p, r, p.Port)); }
        foreach (var (peer, route, port) in due) _ = Task.Run(() => CheckRouteAsync(peer, route, port));
    }

    private async Task CheckRouteAsync(Peer peer, Route route, int port)
    {
        bool open = false;
        try
        {
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(route.Address, port, limit.Token).ConfigureAwait(false);
            open = true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
        bool changed = false, first;
        lock (_lock)
        {
            first = route.Open != open;
            route.Open = open; route.Checked = DateTime.UtcNow; route.Checking = false;
            if (_routes.TryGetValue(peer.DeviceId, out var routes) && routes.Contains(route)) changed = Choose(peer, routes);
        }
        if (first && !open) _audit.Log(new AuditEntry
        {
            Category = AuditCategory.Peer, Action = "PeerNotReachable", Status = "Warning", PeerName = peer.Name, PeerIp = route.Address.ToString(), PeerDeviceId = peer.DeviceId,
            Summary = $"{peer.Name} announces itself at {route.Address}, but accepts no connection on TCP {port}. Usually its firewall or antivirus.",
        });
        if (changed) PeersChanged?.Invoke();
    }

    private static string Trim(string? s, int max)
    {
        s ??= "";
        s = new string(s.Where(c => !char.IsControl(c)).ToArray());
        return s.Length <= max ? s : s[..max];
    }
}
