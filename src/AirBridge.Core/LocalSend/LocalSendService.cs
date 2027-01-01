using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace AirBridge.Core.LocalSend;

/// <summary>
/// Phones, tablets, Macs and Linux PCs: speaks the open LocalSend protocol (v2), so AirBridge can exchange files with the free LocalSend
/// app. Written from the published protocol description. Runs only while Transfer Mode is active, HTTPS only.
/// This file: finding devices and serving requests. Receiving is in <see cref="LocalSendReceive"/>, sending in <see cref="LocalSendSend"/>.
/// </summary>
public sealed class LocalSendService : IAsyncDisposable, IUploadHost
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.167");
    private static readonly TimeSpan PeerTtl = TimeSpan.FromSeconds(35);
    private const int MaxPeers = 64, MaxPinAttempts = 5;

    internal SettingsStore Settings { get; }
    internal AuditDatabase Audit { get; }
    internal FileTransferService Transfer { get; }
    private readonly DeviceCertificate _cert;
    private readonly DeviceIdentity _self;

    private readonly object _lock = new();
    private readonly Dictionary<string, (Peer Peer, LsInfo Info)> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IPAddress, int> _wrongPins = new();
    private readonly List<LocalSendReceive> _incoming = new();
    private readonly SemaphoreSlim _slots = new(40, 40);

    private IPAddress? _only;
    private readonly HashSet<IPAddress> _joined = new();
    private int _port;
    private TcpListener? _tcp;
    private Socket? _udp;
    private CancellationTokenSource? _cts;

    public event Action? PeersChanged;

    /// <summary>The receiving phone wants a PIN: (device name, was the last one wrong) → PIN, or null to give up.</summary>
    public Func<string, bool, Task<string?>>? PinHandler { get; set; }

    SettingsStore IUploadHost.Settings => Settings;
    AuditDatabase IUploadHost.Audit => Audit;
    FileTransferService IUploadHost.Transfer => Transfer;
    void IUploadHost.Forget(LocalSendReceive r) => Forget(r);
    public bool IsRunning => _cts is { IsCancellationRequested: false };

    public LocalSendService(SettingsStore settings, AuditDatabase audit, DeviceCertificate cert, DeviceIdentity self, FileTransferService transfer)
    {
        Settings = settings; Audit = audit; _cert = cert; _self = self; Transfer = transfer;
        transfer.Phones = this;
    }

    public IReadOnlyList<Peer> Peers { get { lock (_lock) return _peers.Values.Select(p => p.Peer).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(); } }

    internal LsInfo SelfInfo(bool? announce = null) => new()
    {
        Alias = _self.Name, Version = Ls.ProtocolVersion, DeviceModel = "Windows", DeviceType = "desktop", Fingerprint = _cert.Fingerprint,
        Port = _port, Protocol = "https", Download = false, Announce = announce,
    };

    // ------------------------------------------------------------------------------------ start / stop

    /// <param name="only">Work on this address only (tests); null = on all networks of this PC.</param>
    public void Start(int port, IPAddress? only = null)
    {
        if (IsRunning) return;
        _port = port; _only = only;
        var tcp = new TcpListener(only ?? IPAddress.Any, port);
        tcp.Start(32);
        Socket? udp = null;
        try
        {
            udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try { if (OperatingSystem.IsWindows()) udp.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch (SocketException) { }
            udp.Bind(new IPEndPoint(IPAddress.Any, port));
            udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        }
        catch { udp?.Dispose(); tcp.Stop(); throw; }

        _tcp = tcp; _udp = udp;
        var cts = _cts = new CancellationTokenSource();
        lock (_lock) { _peers.Clear(); _wrongPins.Clear(); }
        _joined.Clear();
        JoinNetworks();
        _ = Task.Run(() => AcceptLoopAsync(tcp, cts.Token));
        _ = Task.Run(() => HearLoopAsync(udp, cts.Token));
        _ = Task.Run(() => AnnounceLoopAsync(cts.Token));
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts == null) return;
        _cts = null;
        List<LocalSendReceive> open; lock (_lock) open = _incoming.ToList();
        foreach (var r in open) r.Stop("Transfer Mode stopped.");
        cts.Cancel();
        try { _tcp?.Stop(); } catch (SocketException) { }
        _udp?.Dispose();
        _tcp = null; _udp = null;
        lock (_lock) _peers.Clear();
        PeersChanged?.Invoke();
        await Task.Delay(100).ConfigureAwait(false);         // let handlers unwind and delete partial files
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    // ------------------------------------------------------------------------------------ finding devices

    private volatile bool _quiet, _searchNow;
    /// <summary>Nobody is looking at the app: still found and still listening, but it does not go through all neighbours again and again.</summary>
    public bool Quiet { get => _quiet; set { if (_quiet && !value) _searchNow = true; _quiet = value; } }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        byte[] hello = JsonSerializer.SerializeToUtf8Bytes(SelfInfo(announce: true), Ls.Json);
        try
        {
            for (int i = 0; ; i++)
            {
                JoinNetworks();
                Multicast(hello);
                Expire();
                // Many routers do not pass multicast between Wi-Fi devices. While nobody is found, ask every neighbour, as LocalSend itself does.
                bool alone; lock (_lock) alone = _peers.Count == 0;
                bool now = _searchNow; _searchNow = false;
                if (alone && _only == null && (now || i == 3 || !_quiet && i > 3 && i < 40 && i % 6 == 3 || i % (_quiet ? 60 : 30) == 3)) await SearchAsync(ct).ConfigureAwait(false);
                await Task.Delay(i < 3 ? 700 : 10_000, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>Joins the multicast group on adapters that appeared since the last time.</summary>
    private void JoinNetworks()
    {
        var now = LocalNet.Use(_only);
        lock (_joined)
        {
            _joined.RemoveWhere(j => !now.Contains(j));
            foreach (var a in now)
                if (!_joined.Contains(a))
                    try { _udp?.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, a)); _joined.Add(a); }
                    catch (SocketException) { _joined.Add(a); /* already a member, or an adapter without multicast */ }
                    catch (ObjectDisposedException) { }
        }
    }

    private readonly object _sending = new();
    private void Multicast(byte[] message)
    {
        lock (_sending)
            foreach (var a in LocalNet.Use(_only))
                try
                {
                    if (_udp is not { } u) return;
                    u.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.GetAddressBytes());
                    u.SendTo(message, new IPEndPoint(Group, _port));
                }
                catch (SocketException) { /* this link is down for a moment */ }
                catch (ObjectDisposedException) { return; }
    }

    /// <summary>Knocks on the LocalSend port of every address in the small networks around this PC.</summary>
    private async Task SearchAsync(CancellationToken ct)
    {
        var targets = LocalNet.Addresses().SelectMany(LocalNet.Neighbours).Distinct().Take(1024).ToList();
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = ct }, async (address, token) =>
        {
            try
            {
                using (var tcp = new TcpClient(AddressFamily.InterNetwork))
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(700);
                    await tcp.ConnectAsync(address, _port, limit.Token).ConfigureAwait(false);
                }
                await ProbeAsync(address, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException) { }
        }).ConfigureAwait(false);
    }

    private async Task HearLoopAsync(Socket udp, CancellationToken ct)
    {
        var buf = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await udp.ReceiveFromAsync(buf.AsMemory(), SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                var from = ((IPEndPoint)r.RemoteEndPoint).Address;
                LsInfo info;
                try { info = Ls.Parse<LsInfo>(buf.AsSpan(0, r.ReceivedBytes)); } catch (HttpProblem) { continue; }
                if (!Remember(info, from)) continue;
                if (info.Announce == true) _ = Task.Run(() => IntroduceAsync(info, from, ct), ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { break; }
            catch (SocketException) { try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
        }
    }

    /// <summary>Answers an announcement: over HTTPS if possible, otherwise by multicast.</summary>
    private async Task IntroduceAsync(LsInfo to, IPAddress address, CancellationToken ct)
    {
        try
        {
            using var http = Client(to.Fingerprint);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            using var r = await http.PostAsJsonAsync(Url(address, to.Port, "register"), SelfInfo(), Ls.Json, limit.Token).ConfigureAwait(false);
            if (r.IsSuccessStatusCode) return;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
        if (!ct.IsCancellationRequested) Multicast(JsonSerializer.SerializeToUtf8Bytes(SelfInfo(announce: false), Ls.Json));
    }

    /// <summary>For networks that block multicast: asks one address directly. True if a device answered.</summary>
    public async Task<bool> ProbeAsync(IPAddress address, CancellationToken ct = default)
    {
        if (!IsRunning) return false;
        string seen = "";
        try
        {
            using var http = Client(null, f => seen = f);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            using var r = await http.PostAsJsonAsync(Url(address, _port, "register"), SelfInfo(), Ls.Json, limit.Token).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode) return false;
            var info = await r.Content.ReadFromJsonAsync<LsInfo>(Ls.Json, limit.Token).ConfigureAwait(false);
            if (info == null) return false;
            info.Fingerprint = seen; info.Protocol = "https"; info.Port = _port;         // what the connection proved, not what the text claims
            return Remember(info, address);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException) { return false; }
    }

    /// <summary>Everything here comes from strangers. False = ignored.</summary>
    private bool Remember(LsInfo i, IPAddress address)
    {
        if (!IsRunning || i.Fingerprint is not { Length: 64 } fp || !fp.All(char.IsAsciiHexDigit)) return false;      // no certificate = no encryption
        if (string.Equals(fp, _cert.Fingerprint, StringComparison.OrdinalIgnoreCase) || address.Equals(_only) || _only == null && LocalNet.IsMine(address)) return false;
        if (i.Port is < 1 or > 65535 || i.Protocol != "https" || address.AddressFamily != AddressFamily.InterNetwork) return false;

        string name = Ls.Clean(i.Alias, 48, address.ToString()), model = Ls.Clean(i.DeviceModel, 32, "");
        string type = i.DeviceType is "mobile" or "web" or "headless" or "server" ? i.DeviceType : "desktop";
        bool isNew, changed;
        var peer = new Peer
        {
            Kind = PeerKind.LocalSend, DeviceId = "ls:" + fp.ToLowerInvariant(), Name = name, Os = model.Length > 0 ? model : type == "mobile" ? "Phone or tablet" : "LocalSend",
            Address = address, Port = i.Port, LinkDescription = "LocalSend", Fingerprint = fp, DeviceType = type, LastSeenUtc = DateTime.UtcNow, FirstSeenUtc = DateTime.UtcNow,
        };
        lock (_lock)
        {
            isNew = !_peers.TryGetValue(fp, out var old);
            if (isNew && _peers.Count >= MaxPeers) return false;
            changed = isNew || old.Peer.Name != name || !old.Peer.Address.Equals(address) || old.Peer.Port != i.Port;
            _peers[fp] = (peer, i);
        }
        if (isNew) Audit.Log(new AuditEntry { Category = AuditCategory.Peer, Action = "PeerDiscovered", Summary = $"{name} appeared at {address} (LocalSend, {type})", PeerName = name, PeerIp = address.ToString(), PeerDeviceId = peer.DeviceId });
        if (changed) PeersChanged?.Invoke();
        return true;
    }

    private void Expire()
    {
        int gone = 0;
        lock (_lock)
            foreach (var k in _peers.Where(p => p.Value.Peer.LastSeenUtc < DateTime.UtcNow - PeerTtl).Select(p => p.Key).ToList()) { _peers.Remove(k); gone++; }
        if (gone > 0) PeersChanged?.Invoke();
    }

    // ------------------------------------------------------------------------------------ HTTPS client

    internal static string Url(IPAddress address, int port, string path) => $"https://{address}:{port}{Ls.Base}{path}";

    /// <summary>Accepts exactly one certificate: the one the device announced. Presents ours, so the other side can check us as well.</summary>
    internal HttpClient Client(string? fingerprint, Action<string>? seen = null)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (c, ct) => System.Net.IPAddress.TryParse(c.DnsEndPoint.Host, out var ip)
                ? (await Wire.ConnectAsync(ip, c.DnsEndPoint.Port, ct).ConfigureAwait(false)).GetStream() : throw new IOException("Only addresses are used."),
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(8), AutomaticDecompression = DecompressionMethods.None,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                LocalCertificateSelectionCallback = (_, _, _, _, _) => _cert.Certificate,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert == null) return false;
                    string fp = DeviceCertificate.FingerprintOf(cert);
                    seen?.Invoke(fp);
                    return fingerprint == null || string.Equals(fp, fingerprint, StringComparison.OrdinalIgnoreCase);
                },
            },
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // ------------------------------------------------------------------------------------ HTTPS server

    private async Task AcceptLoopAsync(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var tcp = await l.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => ServeAsync(tcp, ct), CancellationToken.None);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { break; }
            catch (SocketException) { try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
        }
    }

    private async Task ServeAsync(TcpClient tcp, CancellationToken ct)
    {
        using var owned = tcp;
        if (!_slots.Wait(0, CancellationToken.None)) return;                     // flood protection
        try
        {
            tcp.NoDelay = true;
            var remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
            string proven = "";
            await using var ssl = new SslStream(tcp.GetStream(), false);
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _cert.Certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = true,                              // asks for one; newer LocalSend versions have it, older ones do not
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, cert, _, _) => { if (cert != null) proven = DeviceCertificate.FingerprintOf(cert); return true; },
                }, limit.Token).ConfigureAwait(false);
            }

            var http = new HttpConnection(ssl);
            while (true)
            {
                HttpRequestHead? head = null;
                int status; byte[]? body = null; bool keep = false;
                try
                {
                    head = await http.ReadHeadAsync(ct).ConfigureAwait(false);
                    if (head == null) return;
                    (status, object? answer) = await DispatchAsync(http, head, remote, proven, ct).ConfigureAwait(false);
                    body = answer == null ? null : JsonSerializer.SerializeToUtf8Bytes(answer, answer.GetType(), Ls.Json);
                    keep = head.KeepAlive && status < 300;
                }
                catch (HttpProblem p) { status = p.Status; body = JsonSerializer.SerializeToUtf8Bytes(new { message = p.Message }, Ls.Json); }
                await http.RespondAsync(status, body, keep, ct).ConfigureAwait(false);
                if (!keep) { await ssl.ShutdownAsync().ConfigureAwait(false); return; }
            }
        }
        catch (Exception) { /* a broken or hostile connection concerns nobody else */ }
        finally { _slots.Release(); }
    }

    private async Task<(int, object?)> DispatchAsync(HttpConnection http, HttpRequestHead head, IPAddress remote, string proven, CancellationToken ct)
    {
        if (!head.Path.StartsWith(Ls.Base, StringComparison.Ordinal)) throw new HttpProblem(404, "Not found");
        string route = head.Path[Ls.Base.Length..];
        if (route == "info" && head.Method == "GET") return (200, SelfInfo());
        if (head.Method != "POST") throw new HttpProblem(405, "Method not allowed");
        switch (route)
        {
            case "register":
            {
                var info = Ls.Parse<LsInfo>(await http.ReadSmallBodyAsync(head, 16 * 1024, ct).ConfigureAwait(false));
                if (proven.Length == 0 || string.Equals(proven, info.Fingerprint, StringComparison.OrdinalIgnoreCase)) Remember(info, remote);
                return (200, SelfInfo());
            }
            case "prepare-upload":
            {
                var request = Ls.Parse<LsPrepareRequest>(await http.ReadSmallBodyAsync(head, 32 * 1024 * 1024, ct).ConfigureAwait(false));
                CheckPin(head, remote);
                if (request.Info != null) Remember(request.Info, remote);
                LocalSendReceive session;
                lock (_lock)
                {
                    if (_incoming.Count(r => !r.IsOver) >= 6 || _incoming.Any(r => r.IsWaiting && r.Remote.Equals(remote))) throw new HttpProblem(409, "Busy");
                    session = new LocalSendReceive(this, request, remote, proven);
                    _incoming.Add(session);
                }
                try { return await session.AskAsync(http, ct).ConfigureAwait(false); }
                finally { if (session.IsOver) Forget(session); }
            }
            case "upload":
                return (await Find(head, remote).UploadAsync(http, head, ct).ConfigureAwait(false), null);
            case "cancel":
            {
                head.Query.TryGetValue("sessionId", out var id);
                List<LocalSendReceive> hit;
                lock (_lock) hit = _incoming.Where(r => r.Remote.Equals(remote) && (string.IsNullOrEmpty(id) ? r.IsWaiting : r.SessionId == id)).ToList();
                foreach (var r in hit) r.CancelledBySender();
                return (200, null);
            }
            default: throw new HttpProblem(404, "Not found");
        }
    }

    private LocalSendReceive Find(HttpRequestHead head, IPAddress remote)
    {
        head.Query.TryGetValue("sessionId", out var id);
        lock (_lock)
            return _incoming.FirstOrDefault(r => r.SessionId == id && r.Remote.Equals(remote) && !r.IsOver) ?? throw new HttpProblem(403, "Unknown session");
    }

    internal void Forget(LocalSendReceive r) { lock (_lock) _incoming.Remove(r); }

    private void CheckPin(HttpRequestHead head, IPAddress remote)
    {
        string pin = Settings.Current.PhonesPin;
        if (pin.Length == 0) return;
        head.Query.TryGetValue("pin", out var given);
        lock (_lock)
        {
            if (_wrongPins.GetValueOrDefault(remote) >= MaxPinAttempts) throw new HttpProblem(429, "Too many attempts");
            if (given != null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(pin))) { _wrongPins.Remove(remote); return; }
            if (!string.IsNullOrEmpty(given)) _wrongPins[remote] = _wrongPins.GetValueOrDefault(remote) + 1;
        }
        throw new HttpProblem(401, string.IsNullOrEmpty(given) ? "PIN required" : "Invalid PIN");
    }

    // ------------------------------------------------------------------------------------ sending

    internal TransferJob Send(PeerEndpoint peer, IReadOnlyList<string> paths) => new LocalSendSend(this, peer, paths, null).Start();
    internal TransferJob SendText(PeerEndpoint peer, string text) => new LocalSendSend(this, peer, Array.Empty<string>(), text).Start();
}
