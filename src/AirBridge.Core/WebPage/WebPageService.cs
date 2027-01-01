using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AirBridge.Core.WebPage;

/// <summary>
/// For iPhones and everything else without a suitable app: a page that this PC serves to the local network. The person scans a QR code and
/// sends or fetches files in the browser. It is plain HTTP, because no browser accepts a certificate for a private address, so it is
/// switched on by hand, lives only as long as Transfer Mode, and its address contains 128 random bits.
/// </summary>
public sealed class WebPageService : IAsyncDisposable, IUploadHost
{
    private static readonly TimeSpan PeerTtl = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan OfferLife = TimeSpan.FromMinutes(10);

    private sealed class Visitor { public required Peer Peer; public readonly List<WebSend> Offers = new(); }

    internal SettingsStore Settings { get; }
    internal FileTransferService Transfer { get; }
    private readonly AuditDatabase _audit;
    private readonly DeviceIdentity _self;
    private readonly object _lock = new();
    private readonly Dictionary<string, Visitor> _visitors = new(StringComparer.Ordinal);
    private readonly List<LocalSendReceive> _incoming = new();
    private readonly SemaphoreSlim _slots = new(32, 32);
    private TcpListener? _tcp;
    private CancellationTokenSource? _cts;
    private string _token = "";
    private IPAddress? _only;
    private int _port;
    private Timer? _expiry;

    public event Action? Changed;

    SettingsStore IUploadHost.Settings => Settings;
    AuditDatabase IUploadHost.Audit => _audit;
    FileTransferService IUploadHost.Transfer => Transfer;
    void IUploadHost.Forget(LocalSendReceive r) { lock (_lock) _incoming.Remove(r); }

    public bool IsOpen => _cts is { IsCancellationRequested: false };
    /// <summary>What the QR code contains. Empty while the page is closed.</summary>
    public string Address => IsOpen && (_only ?? LocalNet.ForPhones()) is { } a ? AddressAt(a) : "";
    /// <summary>The same page, for a phone that is in one particular network of this PC.</summary>
    public string AddressAt(IPAddress a) => IsOpen ? $"http://{a}:{_port}/{_token}/" : "";

    public WebPageService(SettingsStore settings, AuditDatabase audit, DeviceIdentity self, FileTransferService transfer)
    {
        Settings = settings; _audit = audit; _self = self; Transfer = transfer;
        transfer.Page = this;
    }

    public IReadOnlyList<Peer> Peers { get { lock (_lock) return _visitors.Values.Select(v => v.Peer).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(); } }

    /// <param name="only">Work on this address only (tests); null = on all networks of this PC.</param>
    public void Open(int port, IPAddress? only = null)
    {
        if (IsOpen) return;
        var tcp = new TcpListener(only ?? IPAddress.Any, port);
        tcp.Start(16);
        _tcp = tcp; _only = only; _port = port;
        _token = QuickShare.Frames.Base64Url(RandomNumberGenerator.GetBytes(16));             // new every time: old links stop working
        var cts = _cts = new CancellationTokenSource();
        _expiry = new Timer(_ => Expire(), null, 5000, 5000);
        _ = Task.Run(() => AcceptAsync(tcp, cts.Token));
        _audit.Log(AuditCategory.Security, "PageOpened", $"The page for phones without an app is open on port {port}.");
        Changed?.Invoke();
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts == null) return;
        _cts = null;
        _expiry?.Dispose(); _expiry = null;
        List<LocalSendReceive> open; List<WebSend> offers;
        lock (_lock) { open = _incoming.ToList(); offers = _visitors.Values.SelectMany(v => v.Offers).ToList(); _visitors.Clear(); }
        foreach (var r in open) r.Stop("The page was closed.");
        foreach (var o in offers) o.End(TransferStatus.Cancelled, "The page was closed.");
        cts.Cancel();
        try { _tcp?.Stop(); } catch (SocketException) { }
        _tcp = null;
        _audit.Log(AuditCategory.Security, "PageClosed", "The page for phones without an app is closed.");
        Changed?.Invoke();
        await Task.Delay(100).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private void Expire()
    {
        bool gone = false; var late = new List<WebSend>();
        lock (_lock)
            foreach (var (k, v) in _visitors.ToList())
            {
                late.AddRange(v.Offers.Where(o => !o.IsBusy && DateTime.UtcNow - o.Created > OfferLife));
                v.Offers.RemoveAll(o => o.IsOver);
                if (DateTime.UtcNow - v.Peer.LastSeenUtc > PeerTtl && v.Offers.Count == 0) { _visitors.Remove(k); gone = true; }
            }
        foreach (var o in late) o.End(TransferStatus.Failed, "Nobody downloaded it. Keep the page open on the phone.");
        if (gone) Changed?.Invoke();
    }

    // ------------------------------------------------------------------------------------ sending: put on the page, the phone fetches

    internal TransferJob Send(PeerEndpoint peer, IReadOnlyList<string> paths) => Offer(new WebSend(this, peer, paths, null), peer);
    internal TransferJob SendText(PeerEndpoint peer, string text) => Offer(new WebSend(this, peer, Array.Empty<string>(), text), peer);

    private TransferJob Offer(WebSend send, PeerEndpoint peer)
    {
        Transfer.Register(send.Job);
        bool there;
        lock (_lock) { there = _visitors.TryGetValue(peer.DeviceId, out var v) && IsOpen; if (there) v!.Offers.Add(send); }
        if (!there) send.End(TransferStatus.Failed, $"{peer.Name} has closed the page. Scan the QR code again.");
        else _ = Task.Run(send.PrepareAsync);
        return send.Job;
    }

    // ------------------------------------------------------------------------------------ server

    private async Task AcceptAsync(TcpListener l, CancellationToken ct)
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
        if (!_slots.Wait(0, CancellationToken.None)) return;
        try
        {
            tcp.NoDelay = true;
            var remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
            var http = new HttpConnection(tcp.GetStream());
            while (true)
            {
                int status; byte[]? body = null; bool keep = false;
                try
                {
                    if (await http.ReadHeadAsync(ct).ConfigureAwait(false) is not { } head) return;
                    var (code, answer, done) = await DispatchAsync(http, head, remote, ct).ConfigureAwait(false);
                    if (done) { tcp.Client.Shutdown(SocketShutdown.Send); await Task.Delay(500, ct).ConfigureAwait(false); return; }       // already answered
                    status = code; keep = head.KeepAlive && status < 300;
                    body = answer == null ? null : JsonSerializer.SerializeToUtf8Bytes(answer, answer.GetType(), Ls.Json);
                }
                catch (HttpProblem p) { status = p.Status; body = JsonSerializer.SerializeToUtf8Bytes(new { message = p.Message }, Ls.Json); }
                await http.RespondAsync(status, body, keep, ct).ConfigureAwait(false);
                if (!keep) { tcp.Client.Shutdown(SocketShutdown.Send); await Task.Delay(500, ct).ConfigureAwait(false); return; }
            }
        }
        catch (Exception) { /* a broken or hostile connection concerns nobody else */ }
        finally { _slots.Release(); }
    }

    private async Task<(int Status, object? Answer, bool Done)> DispatchAsync(HttpConnection http, HttpRequestHead head, IPAddress remote, CancellationToken ct)
    {
        // The Host check stops other web sites from reaching us through a manipulated DNS name.
        if (!head.Headers.TryGetValue("Host", out var host) || !host.EndsWith(":" + _port, StringComparison.Ordinal) || !IPAddress.TryParse(host[..host.LastIndexOf(':')], out var here) || !(here.Equals(_only) || LocalNet.IsMine(here))) throw new HttpProblem(404, "Not found");
        var parts = head.Path.Split('/');                                                       // "", token, route
        if (parts.Length != 3 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(parts[1]), Encoding.UTF8.GetBytes(_token))) throw new HttpProblem(404, "Not found");
        string route = parts[2];
        if (head.Method == "GET")
            switch (route)
            {
                case "": await PageAsync(http, ct).ConfigureAwait(false); return (200, null, true);
                case "file": case "zip":
                    await Offered(head).ServeAsync(http, route == "zip" ? -1 : Number(head, "i"), ct).ConfigureAwait(false);
                    return (200, null, true);
                default: throw new HttpProblem(404, "Not found");
            }
        if (head.Method != "POST") throw new HttpProblem(405, "Method not allowed");
        switch (route)
        {
            case "state":                                                                       // the page asks every two seconds: "anything for me?"
            {
                var hello = Ls.Parse<PageHello>(await http.ReadSmallBodyAsync(head, 4096, ct).ConfigureAwait(false));
                return (200, new { offers = Visit(hello, remote).Where(o => o.IsReady).Select(o => o.Describe()).ToList() }, false);
            }
            case "prepare-upload":
            {
                var request = Ls.Parse<LsPrepareRequest>(await http.ReadSmallBodyAsync(head, 16 * 1024 * 1024, ct).ConfigureAwait(false));
                LocalSendReceive session;
                lock (_lock)
                {
                    if (_incoming.Count(r => !r.IsOver) >= 6 || _incoming.Any(r => r.IsWaiting && r.Remote.Equals(remote))) throw new HttpProblem(409, "Busy");
                    session = new LocalSendReceive(this, request, remote, "", PeerKind.Browser);
                    _incoming.Add(session);
                }
                try { var (status, answer) = await session.AskAsync(http, ct).ConfigureAwait(false); return (status, answer, false); }
                finally { if (session.IsOver) ((IUploadHost)this).Forget(session); }
            }
            case "upload": return (await Session(head, remote).UploadAsync(http, head, ct).ConfigureAwait(false), null, false);
            case "cancel": Session(head, remote).CancelledBySender(); return (200, null, false);
            case "decline": Offered(head).End(TransferStatus.Declined, "Declined on the phone."); return (200, null, false);
            case "taken": Offered(head).TextTaken(); return (200, null, false);
            default: throw new HttpProblem(404, "Not found");
        }
    }

    private sealed class PageHello { public string? Id { get; set; } public string? Name { get; set; } public string? Type { get; set; } }

    private List<WebSend> Visit(PageHello h, IPAddress remote)
    {
        if (h.Id is not { Length: 32 } id || !id.All(char.IsAsciiHexDigit)) throw new HttpProblem(400, "Bad id");
        string key = "web:" + id;
        bool isNew; List<WebSend> offers;
        string name = Ls.Clean(h.Name, 40, "Phone");
        lock (_lock)
        {
            isNew = !_visitors.TryGetValue(key, out var v);
            if (isNew)
            {
                if (_visitors.Count >= 16) throw new HttpProblem(429, "Too many devices");
                _visitors[key] = v = new Visitor { Peer = new Peer { Kind = PeerKind.Browser, DeviceId = key, Name = name, Os = "Browser", DeviceType = h.Type == "desktop" ? "desktop" : "mobile", LinkDescription = "Page of this PC", FirstSeenUtc = DateTime.UtcNow } };
            }
            v!.Peer.Address = remote; v.Peer.LastSeenUtc = DateTime.UtcNow;
            offers = v.Offers.ToList();
        }
        if (isNew)
        {
            _audit.Log(new AuditEntry { Category = AuditCategory.Peer, Action = "PeerDiscovered", Summary = $"{name} opened the page of this PC from {remote}.", PeerName = name, PeerIp = remote.ToString() });
            Changed?.Invoke();
        }
        return offers;
    }

    private static int Number(HttpRequestHead head, string key) => head.Query.TryGetValue(key, out var s) && int.TryParse(s, System.Globalization.NumberStyles.None, null, out int n) ? n : throw new HttpProblem(404, "Not found");

    private WebSend Offered(HttpRequestHead head)
    {
        head.Query.TryGetValue("o", out var id);
        lock (_lock) return _visitors.Values.SelectMany(v => v.Offers).FirstOrDefault(o => o.Id == id && !o.IsOver) ?? throw new HttpProblem(404, "This file is not offered any more.");
    }

    private LocalSendReceive Session(HttpRequestHead head, IPAddress remote)
    {
        head.Query.TryGetValue("sessionId", out var id);
        lock (_lock) return _incoming.FirstOrDefault(r => r.SessionId == id && r.Remote.Equals(remote) && !r.IsOver) ?? throw new HttpProblem(403, "Unknown session");
    }

    // ------------------------------------------------------------------------------------ the page itself

    private static readonly string Html = ReadHtml();

    private static string ReadHtml()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("page.html")!;
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    private async Task PageAsync(HttpConnection http, CancellationToken ct)
    {
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        byte[] page = Encoding.UTF8.GetBytes(Html.Replace("{{nonce}}", nonce).Replace("{{pc}}", WebUtility.HtmlEncode(_self.Name)));
        var s = await http.BeginAsync("text/html; charset=utf-8", page.Length, SafeHeaders +
            $"Content-Security-Policy: default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; connect-src 'self'; img-src data:; form-action 'none'; frame-ancestors 'none'; base-uri 'none'\r\n", ct).ConfigureAwait(false);
        await s.WriteAsync(page, ct).ConfigureAwait(false);
    }

    internal const string SafeHeaders = "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nCross-Origin-Resource-Policy: same-origin\r\n";
}

/// <summary>Files (or a text) that wait on the page until the phone fetches them.</summary>
internal sealed class WebSend
{
    private readonly WebPageService _svc;
    private readonly IReadOnlyList<string> _paths;
    private readonly string? _text;
    private readonly IPAddress _peer;
    private readonly CancellationTokenSource _cts = new();
    private readonly PauseGate _gate = new();
    private int _busy, _ended;
    private volatile bool _ready;

    public string Id { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public DateTime Created { get; private set; } = DateTime.UtcNow;
    public TransferJob Job { get; }
    public bool IsReady => _ready && !IsOver;
    public bool IsOver => Job.IsFinished;
    public bool IsBusy => Volatile.Read(ref _busy) > 0;

    public WebSend(WebPageService svc, PeerEndpoint peer, IReadOnlyList<string> paths, string? text)
    {
        _svc = svc; _paths = paths; _text = text; _peer = peer.Address;
        Job = new TransferJob { Direction = TransferDirection.Send, Kind = PeerKind.Browser, PeerName = peer.Name, PeerAddress = peer.Address.ToString(), PeerDeviceId = peer.DeviceId };
        Job.CancelHook = () => { End(TransferStatus.Cancelled, null); return Task.CompletedTask; };
        Job.PauseHook = () => { _gate.Pause(); Job.SetStatus(TransferStatus.Paused); return Task.CompletedTask; };
        // A finished offer is not offered again: the page may be gone. Sending again is one click.
        Job.ResumeHook = () => { if (Job.Status == TransferStatus.Paused) { _gate.Resume(); Job.SetStatus(TransferStatus.Transferring); } return Task.CompletedTask; };
    }

    public bool End(TransferStatus status, string? error)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1) return false;
        if (status == TransferStatus.Completed) _svc.Transfer.TouchActivity(); else _cts.Cancel();
        _gate.Resume();
        Job.SetStatus(status, error);
        _svc.Transfer.LogJob(Job);
        return true;
    }

    public async Task PrepareAsync()
    {
        try
        {
            if (_text != null) { int n = Encoding.UTF8.GetByteCount(_text); Job.SetManifest(new() { new FileProgress { Path = "Text", Size = n } }, n, "Text"); }
            else
            {
                var m = await Task.Run(() => Manifest.Build(_paths)).ConfigureAwait(false);
                Job.SetManifest(m.Files, m.Total, m.Title);
            }
            Job.LinkText = LocalNet.LinkTowards(_peer);
            Created = DateTime.UtcNow;
            if (_ended == 1) return;
            Job.SetStatus(TransferStatus.WaitingForAccept);
            _ready = true;
        }
        catch (Exception ex) { End(TransferStatus.Failed, ex.Message); }
    }

    public object Describe() => new
    {
        id = Id, title = Job.Title, size = Job.TotalBytes, count = Job.FileCount, text = _text, busy = IsBusy,
        files = _text != null || Job.FileCount > 100 ? null : Job.Files.Select(f => new { i = f.Id, name = f.Path, size = f.Size, done = f.Status == FileStatus.Done }).ToList(),
    };

    public void TextTaken()
    {
        if (_text == null || !IsReady) return;
        Job.SetBytes(Job.TotalBytes);
        Job.Files[0].Status = FileStatus.Done;
        End(TransferStatus.Completed, null);
    }

    /// <summary>One file, or with index -1 everything as a zip file.</summary>
    public async Task ServeAsync(HttpConnection http, int index, CancellationToken server)
    {
        if (!IsReady || _text != null || index >= Job.FileCount || index < -1) throw new HttpProblem(404, "Not found");
        if (Interlocked.Exchange(ref _busy, 1) == 1) throw new HttpProblem(409, "Already downloading");
        using var both = CancellationTokenSource.CreateLinkedTokenSource(server, _cts.Token);
        var ct = both.Token;
        var files = index < 0 ? Job.Files : new List<FileProgress> { Job.Files[index] };
        long before = Job.Files.Where(f => f.Status == FileStatus.Done).Sum(f => f.Size);
        if (files.Any(f => f.Status == FileStatus.Done)) { before = 0; foreach (var f in Job.Files) f.Status = FileStatus.Pending; }     // asked for again
        Job.SetBytes(before);
        Job.SetStatus(TransferStatus.Transferring);
        try
        {
            if (index >= 0)
            {
                var f = files[0];
                await using var file = Open(f);
                var s = await http.BeginAsync(Ls.MimeOf(f.Path), file.Length, WebPageService.SafeHeaders + Attachment(Path.GetFileName(f.Path)), ct).ConfigureAwait(false);
                await CopyAsync(f, file, s, ct).ConfigureAwait(false);
            }
            else
            {
                string name = files.Count > 0 && files[0].Path.Contains('/') && files.All(f => f.Path.StartsWith(files[0].Path.Split('/')[0] + "/", StringComparison.Ordinal)) ? files[0].Path.Split('/')[0] : "AirBridge files";
                var s = (ChunkedStream)await http.BeginAsync("application/zip", -1, WebPageService.SafeHeaders + Attachment(name + ".zip"), ct).ConfigureAwait(false);
                try
                {
                    await using (var zip = await ZipArchive.CreateAsync(s, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8, ct).ConfigureAwait(false))
                        foreach (var f in files)
                        {
                            try
                            {
                                await using var file = Open(f);
                                var entry = zip.CreateEntry(f.Path, CompressionLevel.NoCompression);        // photos and videos do not shrink; the network is the limit
                                try { entry.LastWriteTime = File.GetLastWriteTime(f.FullPath!); } catch (ArgumentOutOfRangeException) { }
                                await using var target = await entry.OpenAsync(ct).ConfigureAwait(false);
                                await CopyAsync(f, file, target, ct).ConfigureAwait(false);
                            }
                            catch { s.Break(); throw; }                                    // before the archive is closed neatly
                        }
                    await s.FinishAsync(ct).ConfigureAwait(false);
                }
                catch { s.Break(); throw; }
            }
        }
        catch (Exception ex)
        {
            foreach (var f in Job.Files.Where(f => f.Status == FileStatus.Transferring)) f.Status = FileStatus.Pending;
            if (!IsOver && !server.IsCancellationRequested) { Job.SetBytes(before); Job.SetStatus(TransferStatus.WaitingForAccept, ex is IOException or SocketException ? null : ex.Message); }
            throw;                                                                               // closes the connection: the browser shows a failed download, not a short file
        }
        finally { Created = DateTime.UtcNow; Volatile.Write(ref _busy, 0); }
        foreach (var f in files) _svc.Transfer.LogFile(Job, f, "OK");
        if (Job.FilesDone == Job.FileCount) End(TransferStatus.Completed, null); else Job.SetStatus(TransferStatus.WaitingForAccept);
    }

    private static FileStream Open(FileProgress f) => new(f.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string Attachment(string name)
    {
        string plain = new(name.Select(c => c is >= ' ' and < (char)127 and not ('"' or '\\' or '%' or ';') ? c : '_').ToArray());
        return $"Content-Disposition: attachment; filename=\"{plain}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}\r\n";
    }

    private async Task CopyAsync(FileProgress f, FileStream from, Stream to, CancellationToken ct)
    {
        f.Status = FileStatus.Transferring; f.StartedUtc = DateTime.UtcNow; Job.CurrentFile = f.Path;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[256 * 1024];
        long left = from.Length;
        while (left > 0)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            int n = await from.ReadAsync(buf.AsMemory(0, (int)Math.Min(left, buf.Length)), ct).ConfigureAwait(false);
            if (n == 0) throw new InvalidDataException($"{f.Path} became shorter while it was being sent.");
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(60));
                await to.WriteAsync(buf.AsMemory(0, n), limit.Token).ConfigureAwait(false);
            }
            hash.AppendData(buf, 0, n); left -= n;
            Job.AddBytes(n);
        }
        f.Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        f.CompletedUtc = DateTime.UtcNow; f.Status = FileStatus.Done;
    }
}
