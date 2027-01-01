using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace AirBridge.Core.Transfer;

public sealed record PeerEndpoint(IPAddress Address, int Port, string Name, string DeviceId, string? Fingerprint, string? Mac, string? Os,
    PeerKind Kind = PeerKind.AirBridge, IReadOnlyList<IPAddress>? Others = null, bool ByCall = false)
{
    public static PeerEndpoint From(Peer p) => new(p.Address, p.Port, p.Name, p.DeviceId, p.Fingerprint, p.Mac, p.Os, p.Kind, p.OtherAddresses, p.ByCall);
}

public sealed class IncomingTransferRequest
{
    public required TransferJob Job { get; init; }
    public required string PeerName { get; init; }
    public required string PeerOs { get; init; }
    public required string PeerAddress { get; init; }
    public string? PeerMac { get; init; }
    public required string Fingerprint { get; init; }
    /// <summary>Six digits, formatted "123 456". Must match the code shown on the sending PC. Empty for phones.</summary>
    public required string PairingCode { get; init; }
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
    public IReadOnlyList<string> SampleNames { get; init; } = Array.Empty<string>();
    public bool PeerIsTrusted { get; init; }
    public PeerKind Kind { get; init; }
    /// <summary>False when the device cannot prove its identity, so "remember" would be worthless.</summary>
    public bool CanRemember { get; init; } = true;
    /// <summary>What was selected on the other side: whole folders and single files.</summary>
    public IReadOnlyList<IncomingItem> Items { get; init; } = Array.Empty<IncomingItem>();
    /// <summary>A phone sent a message instead of files: this is the message.</summary>
    public string? Text { get; init; }
}

/// <summary>One line in the accept question: a folder with everything in it, or a file.</summary>
public sealed record IncomingItem(string Name, bool IsFolder, int Files, long Bytes)
{
    public static IReadOnlyList<IncomingItem> Summarize(IEnumerable<(string Path, long Size)> files) =>
        files.Select(f => (Path: f.Path.Replace('\\', '/').TrimStart('/'), f.Size))
            .GroupBy(f => f.Path.Split('/')[0], StringComparer.OrdinalIgnoreCase)
            .Select(g => new IncomingItem(g.Key, g.Any(f => f.Path.Contains('/')), g.Count(), g.Sum(f => f.Size)))
            .OrderByDescending(i => i.IsFolder).ThenByDescending(i => i.Bytes).ToList();
}

public sealed record ApprovalResult(bool Accepted, bool RememberDevice = false);

/// <summary>
/// Facade of the transfer engine: TLS listener for incoming sessions + factory for outgoing ones.
/// Each transfer = 1 control connection + N parallel data connections (default 4), 4 MiB chunks,
/// out-of-order chunk writes at absolute offsets, single-pass SHA-256 on the sender, re-verification from disk on the receiver.
/// </summary>
public sealed class FileTransferService : IAsyncDisposable
{
    internal SettingsStore Settings { get; }
    internal AuditDatabase Audit { get; }
    internal DeviceCertificate Cert { get; }
    internal DeviceIdentity Self { get; }

    private readonly List<TransferJob> _jobs = new();
    private readonly object _jobsLock = new();
    private readonly ConcurrentDictionary<string, ReceiveSession> _receiveSessions = new();
    private readonly SemaphoreSlim _preAuth = new(16, 16);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    /// <summary>Set by the UI. Must return quickly if the user declines; times out after 2 minutes.</summary>
    public Func<IncomingTransferRequest, Task<ApprovalResult>>? ApprovalHandler { get; set; }

    /// <summary>Somebody sent a piece of text (sender's name, text).</summary>
    public event Action<string, string>? TextReceived;
    internal void RaiseText(string from, string text) => TextReceived?.Invoke(from, text);

    /// <summary>Handles devices that speak the LocalSend protocol.</summary>
    internal LocalSendService? Phones { get; set; }
    /// <summary>Android phones.</summary>
    internal QuickShare.QuickShareService? QuickShare { get; set; }
    /// <summary>Phones that opened the page of this PC.</summary>
    internal WebPage.WebPageService? Page { get; set; }

    public event Action<TransferJob>? JobAdded;
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;
    public bool IsListening => _listener != null;

    public FileTransferService(SettingsStore settings, AuditDatabase audit, DeviceCertificate cert, DeviceIdentity self)
    {
        Settings = settings; Audit = audit; Cert = cert; Self = self;
    }

    public IReadOnlyList<TransferJob> Jobs { get { lock (_jobsLock) return _jobs.ToList(); } }
    public int ActiveJobCount { get { lock (_jobsLock) return _jobs.Count(j => j.IsActive); } }

    internal void TouchActivity() => LastActivityUtc = DateTime.UtcNow;

    internal void Register(TransferJob job)
    {
        lock (_jobsLock) _jobs.Add(job);
        job.Updated += j => { if (j.IsActive) TouchActivity(); };
        TouchActivity();
        JobAdded?.Invoke(job);
    }

    public void RemoveFinishedJobs()
    {
        lock (_jobsLock) _jobs.RemoveAll(j => j.IsFinished);
    }

    // ================================================================================ outgoing

    public TransferJob Send(PeerEndpoint peer, IReadOnlyList<string> paths) => Send(peer, paths, isText: false);

    /// <summary>Sends a piece of text or a link.</summary>
    public TransferJob SendText(PeerEndpoint peer, string text)
    {
        return peer.Kind switch
        {
            PeerKind.LocalSend => Phones!.SendText(peer, text),
            PeerKind.QuickShare => QuickShare!.SendText(peer, text),
            PeerKind.Browser => Page!.SendText(peer, text),
            _ => Send(peer, new[] { Outbox.WriteText(text) }, isText: true),
        };
    }

    private TransferJob Send(PeerEndpoint peer, IReadOnlyList<string> paths, bool isText)
    {
        switch (peer.Kind)
        {
            case PeerKind.LocalSend: return Phones!.Send(peer, paths);
            case PeerKind.QuickShare: return QuickShare!.Send(peer, paths);
            case PeerKind.Browser: return Page!.Send(peer, paths);
        }
        var job = new TransferJob
        {
            Direction = TransferDirection.Send, PeerName = peer.Name, PeerAddress = peer.Address.ToString(),
            PeerMac = peer.Mac, PeerDeviceId = peer.DeviceId, PeerFingerprint = peer.Fingerprint,
        };
        Register(job);
        var session = new SendSession(this, job, peer, paths.ToList(), isText);
        _ = Task.Run(session.StartAsync);
        return job;
    }

    // ================================================================================ incoming

    public void StartListening()
    {
        if (_listener != null) return;
        var l = new TcpListener(IPAddress.Any, Settings.Current.TransferPort);
        l.Start(32);
        _listener = l;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _acceptTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var tcp = await l.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleConnectionAsync(tcp, ct));
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); }
            }
        });
    }

    /// <summary>Stops accepting, and parks running transfers as "Interrupted" (partial data is kept for resume).</summary>
    public async Task StopListeningAsync()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        foreach (var job in Jobs.Where(j => j.IsActive)) job.InterruptHook?.Invoke();
        try { if (_acceptTask != null) await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        await Task.Delay(300).ConfigureAwait(false);      // give sessions a moment to persist resume state
        _acceptTask = null; _cts = null;
    }

    // ------------------------------------------------------------------------------------ the other PC connects instead
    //
    // PC A wants to send, but the firewall of PC B lets nothing in. A asks B with a small datagram; B connects to A and starts with
    // "ABCALL1 " and the number from the datagram. From then on everything is as if A had connected: A is the TLS client, B the server.

    private const string CallPrefix = "ABCALL1 ";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<TcpClient>> _called = new();
    private readonly SemaphoreSlim _answering = new(12, 12);

    /// <summary>Sends the datagram (device id, number). False = nobody there who understands it.</summary>
    internal Func<string, string, bool>? Ring { get; set; }
    /// <summary>The device announces itself right now.</summary>
    internal Func<string, bool>? IsHeard { get; set; }

    internal async Task<TcpClient> CallAsync(PeerEndpoint peer, CancellationToken ct)
    {
        string number = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        var answer = _called[number] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            for (int i = 0; i < 12; i++)
            {
                if (_listener == null || Ring?.Invoke(peer.DeviceId, number) != true) throw new IOException("The other PC cannot be asked to connect.");
                if (await Task.WhenAny(answer.Task, Task.Delay(400, ct)).ConfigureAwait(false) == answer.Task) return await answer.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            throw new IOException("The other PC did not connect.");
        }
        catch { answer.TrySetCanceled(CancellationToken.None); if (answer.Task.Status == TaskStatus.RanToCompletion) answer.Task.Result.Dispose(); throw; }
        finally { _called.TryRemove(number, out _); }
    }

    /// <summary>Does the detour work?</summary>
    internal async Task<bool> TestCallAsync(PeerEndpoint peer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { (await CallAsync(peer, limit.Token).ConfigureAwait(false)).Dispose(); return true; }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { return false; }
    }

    /// <summary>A PC in the same network asked this one to connect to it. It gets what it would get by connecting here, nothing more.</summary>
    internal async Task AnswerAsync(IPAddress address, int port, string number)
    {
        if (_cts is not { IsCancellationRequested: false } cts || !_answering.Wait(0)) return;
        TcpClient? tcp = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            tcp = await Wire.ConnectAsync(address, port, limit.Token).ConfigureAwait(false);
            await tcp.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(CallPrefix + number), limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { tcp?.Dispose(); return; }
        finally { _answering.Release(); }
        await HandleConnectionAsync(tcp, cts.Token).ConfigureAwait(false);
    }

    /// <summary>True: this was an answer to our own call and has been handed to the transfer that waits for it.</summary>
    private async Task<bool> TakeAnswerAsync(TcpClient tcp, CancellationToken ct)
    {
        var first = new byte[1];
        if (await tcp.Client.ReceiveAsync(first, SocketFlags.Peek, ct).ConfigureAwait(false) != 1 || first[0] != CallPrefix[0]) return false;      // TLS starts with 0x16
        var line = new byte[CallPrefix.Length + 32];
        await tcp.GetStream().ReadExactlyAsync(line, ct).ConfigureAwait(false);
        string text = System.Text.Encoding.ASCII.GetString(line);
        if (!text.StartsWith(CallPrefix, StringComparison.Ordinal) || !_called.TryRemove(text[CallPrefix.Length..], out var waiting) || !waiting.TrySetResult(tcp)) tcp.Dispose();
        return true;
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        bool holdingPreAuth = false;
        try
        {
            if (!await _preAuth.WaitAsync(0).ConfigureAwait(false)) { tcp.Dispose(); return; }   // flood protection
            holdingPreAuth = true;

            tcp.NoDelay = true;
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            authCts.CancelAfter(TimeSpan.FromSeconds(10));

            if (await TakeAnswerAsync(tcp, authCts.Token).ConfigureAwait(false)) return;
            var (ssl, peerFp) = await AuthenticateServerAsync(tcp.GetStream(), authCts.Token).ConfigureAwait(false);
            var ctl = new ControlChannel(ssl);
            var first = await ctl.ReceiveAsync(authCts.Token, Proto.MaxPreAuthBytes).ConfigureAwait(false);
            _preAuth.Release(); holdingPreAuth = false;

            var remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
            switch (first.T)
            {
                case "hello":
                    await new ReceiveSession(this, tcp, ssl, ctl, peerFp, remote, first).RunAsync(ct).ConfigureAwait(false);
                    break;
                case "data_hello":
                    await AttachDataStreamAsync(first, ssl, ctl, peerFp, tcp, ct).ConfigureAwait(false);
                    break;
                default:
                    tcp.Dispose();
                    break;
            }
        }
        catch (Exception)
        {
            try { tcp.Dispose(); } catch { }
        }
        finally { if (holdingPreAuth) _preAuth.Release(); }
    }

    internal void RegisterReceive(string sessionId, ReceiveSession s) => _receiveSessions[sessionId] = s;
    internal void UnregisterReceive(string sessionId) => _receiveSessions.TryRemove(sessionId, out _);

    private async Task AttachDataStreamAsync(Msg hello, SslStream ssl, ControlChannel ctl, string peerFp, TcpClient tcp, CancellationToken ct)
    {
        if (hello.SessionId == null || !_receiveSessions.TryGetValue(hello.SessionId, out var session) ||
            !session.ValidateDataHello(hello.Token, peerFp))
        {
            await ctl.SendAsync(new Msg { T = "error", Error = "unknown session" }, ct).ConfigureAwait(false);
            tcp.Dispose();
            return;
        }
        await ctl.SendAsync(new Msg { T = "ok" }, ct).ConfigureAwait(false);
        tcp.ReceiveBufferSize = 1 << 20;
        await session.RunDataStreamAsync(ssl, tcp).ConfigureAwait(false);
    }

    // ================================================================================ TLS helpers

    internal async Task<(SslStream ssl, string remoteFingerprint)> AuthenticateClientAsync(Stream raw, string? expectedFingerprint, CancellationToken ct)
    {
        string remoteFp = "";
        var ssl = new SslStream(raw, false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "airbridge.local",
            ClientCertificates = new System.Security.Cryptography.X509Certificates.X509CertificateCollection { Cert.Certificate },
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            // Self-signed on purpose: trust = pinned fingerprint from discovery + the pairing code the humans compare.
            RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                if (cert == null) return false;
                remoteFp = DeviceCertificate.FingerprintOf(cert);
                return string.IsNullOrEmpty(expectedFingerprint) || string.Equals(remoteFp, expectedFingerprint, StringComparison.OrdinalIgnoreCase);
            },
        }, ct).ConfigureAwait(false);
        return (ssl, remoteFp);
    }

    internal async Task<(SslStream ssl, string remoteFingerprint)> AuthenticateServerAsync(Stream raw, CancellationToken ct)
    {
        string remoteFp = "";
        var ssl = new SslStream(raw, false);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = Cert.Certificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                if (cert == null) return false;
                remoteFp = DeviceCertificate.FingerprintOf(cert);
                return true;
            },
        }, ct).ConfigureAwait(false);
        return (ssl, remoteFp);
    }

    // ================================================================================ audit helpers

    internal void LogFile(TransferJob job, FileProgress f, string status)
    {
        // Hundreds of thousands of "fine" lines would bury the log: beyond this only problems are listed, and the job itself.
        if (status == "OK" && job.FileCount > 5000) return;
        double? mbps = null; long? ms = null;
        if (f.StartedUtc != null && f.CompletedUtc != null)
        {
            ms = (long)(f.CompletedUtc.Value - f.StartedUtc.Value).TotalMilliseconds;
            if (!f.FullyResumed && ms > 0) mbps = f.Size / 1_000_000.0 / (ms.Value / 1000.0);
        }
        Audit.Log(new AuditEntry
        {
            Category = AuditCategory.Transfer,
            Action = job.Direction == TransferDirection.Send ? "FileSent" : "FileReceived",
            Status = status,
            Summary = $"{(job.Direction == TransferDirection.Send ? "Sent to" : "Received from")} {job.PeerName}: {f.Path}" + (f.Error != null && status != "OK" ? $" - {f.Error}" : ""),
            Direction = job.Direction.ToString(), FileName = f.Path, SizeBytes = f.Size, SpeedMBps = mbps, DurationMs = ms,
            Sha256 = f.Sha256,
            HashStatus = f.Status switch { FileStatus.Verified => "Verified", FileStatus.HashMismatch => "MISMATCH", FileStatus.Done => "No checksum from this device", FileStatus.Skipped => "Left out", _ => "Not verified" },
            PeerName = job.PeerName, PeerIp = job.PeerAddress, PeerMac = job.PeerMac, PeerDeviceId = job.PeerDeviceId,
        });
    }

    internal void LogJob(TransferJob job)
    {
        double secs = Math.Max(0.001, job.Elapsed.TotalSeconds);
        long moved = Math.Max(0, job.TransferredBytes - job.ResumedBytes);
        Audit.Log(new AuditEntry
        {
            Category = AuditCategory.Transfer,
            Action = $"Transfer{job.Status}",
            Status = job.Status == TransferStatus.Completed ? "OK" : job.Status is TransferStatus.Cancelled or TransferStatus.Declined or TransferStatus.Interrupted ? "Warning" : "Error",
            Summary = $"{(job.Direction == TransferDirection.Send ? "Send to" : "Receive from")} {job.PeerName}: {job.Title} - {job.Status}" + (job.LinkText.Length > 0 ? $" over {job.LinkText}" : "") +
                      (job.Error != null ? $" ({job.Error})" : ""),
            Direction = job.Direction.ToString(), SizeBytes = job.TotalBytes, DurationMs = (long)(secs * 1000),
            SpeedMBps = moved / 1_000_000.0 / secs,
            PeerName = job.PeerName, PeerIp = job.PeerAddress, PeerMac = job.PeerMac, PeerDeviceId = job.PeerDeviceId,
        });
    }

    internal bool IsTrusted(string fingerprint) => Audit.IsTrusted(fingerprint);

    public async ValueTask DisposeAsync() => await StopListeningAsync().ConfigureAwait(false);
}
