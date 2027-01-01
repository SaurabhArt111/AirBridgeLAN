using System.Buffers;
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace AirBridge.Core.Transfer;

/// <summary>
/// Sender side. Pipeline: one sequential reader (reads + hashes in file order, single pass) → bounded channel →
/// N workers (one TLS data connection each) streaming 4 MiB chunks in parallel. Control messages carry per-file
/// SHA-256 and the receiver's verification results.
/// </summary>
internal sealed class SendSession
{
    private sealed record Chunk(int FileId, int Index, byte[] Buffer, int Length);

    private readonly FileTransferService _svc;
    private readonly TransferJob _job;
    private readonly PeerEndpoint _peer;
    private readonly List<string> _paths;
    private readonly bool _isText;

    private List<FileEntry>? _manifest;
    private CancellationTokenSource _cts = new();
    private PauseGate _gate = new();
    private ControlChannel? _ctl;
    private bool _userCancelled, _remoteCancelled, _interrupted, _accepted;
    private int _running;
    private volatile bool _allResolved;      // every file has its final result: closing sockets are no longer errors
    private int _finalResults;
    private Channel<FileProgress> _again = Channel.CreateUnbounded<FileProgress>();
    private readonly List<IDisposable> _disposables = new();
    private int _caps;                       // extensions the receiver understands
    private PeerEndpoint _way = null!;       // the address that answered

    /// <summary>The file on this PC is the problem, not the connection.</summary>
    private sealed class FileProblem : Exception { public FileProblem(string message) : base(message) { } }

    public SendSession(FileTransferService svc, TransferJob job, PeerEndpoint peer, List<string> paths, bool isText = false)
    {
        _svc = svc; _job = job; _peer = peer; _paths = paths; _isText = isText;
        _job.PauseHook = PauseAsync;
        _job.ResumeHook = ResumeAsync;
        _job.CancelHook = CancelAsync;
        _job.InterruptHook = () => { _interrupted = true; try { _cts.Cancel(); } catch { } };
    }

    public Task StartAsync() => RunAsync();

    // ------------------------------------------------------------------------------------ user commands

    private async Task PauseAsync()
    {
        if (_job.Status != TransferStatus.Transferring) return;
        _gate.Pause();
        _job.SetStatus(TransferStatus.Paused);
        await TrySend(new Msg { T = "pause" }).ConfigureAwait(false);
    }

    private async Task ResumeAsync()
    {
        if (_job.Status == TransferStatus.Paused)
        {
            _gate.Resume();
            _job.SetStatus(TransferStatus.Transferring);
            await TrySend(new Msg { T = "resume" }).ConfigureAwait(false);
        }
        else if (_job.Status is TransferStatus.Interrupted or TransferStatus.Failed)
        {
            // Connection was lost / Transfer Mode stopped: reconnect; the receiver tells us which chunks it already has.
            _ = Task.Run(RunAsync);       // fire-and-forget: the UI command must return immediately
        }
    }

    private async Task CancelAsync()
    {
        if (_job.IsFinished) return;
        _userCancelled = true;
        await TrySend(new Msg { T = "cancel" }).ConfigureAwait(false);
        _gate.Resume();
        try { _cts.Cancel(); } catch { }
        if (_job.Status == TransferStatus.Interrupted) _job.SetStatus(TransferStatus.Cancelled);
    }

    private async Task TrySend(Msg m)
    {
        try { if (_ctl != null) await _ctl.SendAsync(m, CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    // ------------------------------------------------------------------------------------ main flow

    private async Task RunAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;     // never two attempts at once
        _cts = new CancellationTokenSource();
        _gate = new PauseGate();
        _userCancelled = _remoteCancelled = _interrupted = _accepted = false;
        _allResolved = false; _finalResults = 0;
        _again = Channel.CreateUnbounded<FileProgress>();
        _job.ResetForRetry();
        var ct = _cts.Token;

        try
        {
            // Connect first: whether the other PC can be reached at all should not turn out after minutes of reading a folder.
            _job.SetStatus(TransferStatus.Connecting);
            var (ctl, tcp, serverFp) = await OpenControlAsync(ct).ConfigureAwait(false);
            if (_manifest == null)
            {
                _job.SetStatus(TransferStatus.Preparing);
                var reading = Task.Run(() => BuildManifest(ct), ct);
                if (_caps >= 1)
                    while (await Task.WhenAny(reading, Task.Delay(8000, ct)).ConfigureAwait(false) != reading) await ctl.SendAsync(new Msg { T = "wait" }, ct).ConfigureAwait(false);
                else if (await Task.WhenAny(reading, Task.Delay(20_000, ct)).ConfigureAwait(false) != reading)
                {
                    // AirBridge before 1.4 hangs up after 30 seconds without a list: connect again when it is ready.
                    CloseAll();
                    _manifest = await reading.ConfigureAwait(false);
                    _job.SetStatus(TransferStatus.Connecting);
                    (ctl, tcp, serverFp) = await OpenControlAsync(ct).ConfigureAwait(false);
                }
                _manifest ??= await reading.ConfigureAwait(false);
            }

            _job.SetStatus(TransferStatus.WaitingForAccept);
            int chunkSize = _svc.Settings.Current.ChunkSizeMiB * 1024 * 1024;
            var nic = LinkInfo.FindByLocalAddress(((System.Net.IPEndPoint)tcp.Client.LocalEndPoint!).Address);
            _job.LinkText = nic == null ? "" : LinkInfo.Describe(nic);
            int streams = _svc.Settings.Current.AutoTuneStreams && nic != null
                ? LinkInfo.StreamsFor(nic.Speed) : _svc.Settings.Current.ParallelStreams;
            bool parts = _caps >= 1 && _manifest.Count > Proto.FilesPerPart;
            if (parts) foreach (var part in _manifest.Chunk(Proto.FilesPerPart)) await ctl.SendAsync(new Msg { T = "files", Files = part.ToList() }, ct).ConfigureAwait(false);
            await ctl.SendAsync(new Msg { T = "request", Files = parts ? null : _manifest, Total = _job.TotalBytes, ChunkSize = chunkSize, Streams = streams, CanRetry = true, IsText = _isText }, ct).ConfigureAwait(false);

            var resp = await ctl.ReceiveAsync(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(_manifest.Count / 500), ct).ConfigureAwait(false);   // a human has to click Accept, and a long list has to be checked
            if (resp.T == "decline")
            {
                _job.SetStatus(TransferStatus.Declined, resp.Reason ?? "The other PC declined the transfer.");
                _svc.Audit.Log(AuditCategory.Security, "PairingDeclined", $"{_peer.Name} declined the transfer ({resp.Reason}).", "Warning");
                return;
            }
            if (resp.T != "accept" || resp.SessionId == null || resp.Token == null) throw new InvalidDataException("Unexpected reply from the other PC.");
            _accepted = true;
            _svc.Audit.Log(AuditCategory.Security, "PairingAccepted", $"{_peer.Name} accepted the transfer; confirmation code {_job.PairingCode}.");

            chunkSize = Math.Clamp(resp.ChunkSize, 256 * 1024, 32 * 1024 * 1024);
            streams = Math.Clamp(resp.Streams, 1, 16);
            var resume = ApplyResume(resp.Resume, chunkSize);
            foreach (var k in resp.Skip ?? new())
                if ((uint)k.Id < (uint)_job.Files.Count && _job.Files[k.Id] is { Status: FileStatus.Pending } f)
                {
                    f.Status = FileStatus.Skipped; f.Error = "name not possible on the other PC"; _finalResults++;
                    _job.AddBytes(f.Size);
                    _svc.LogFile(_job, f, "Warning");
                }

            // Open the parallel data connections.
            var dataStreams = new List<SslStream>();
            for (int i = 0; i < streams; i++)
                dataStreams.Add(await OpenDataConnectionAsync(i, resp.SessionId, resp.Token, serverFp, ct).ConfigureAwait(false));

            _job.SetStatus(TransferStatus.Transferring);
            await RunPipelineAsync(ctl, dataStreams, resume, chunkSize, ct).ConfigureAwait(false);

            bool allOk = _job.IsComplete;
            if (allOk) _job.NoteSkipped();
            _job.SetStatus(allOk ? TransferStatus.Completed : TransferStatus.Failed,
                allOk ? null : _job.FailureText());
        }
        catch (Exception ex)
        {
            Classify(ex);
        }
        finally
        {
            CloseAll();
            if (_job.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled or TransferStatus.Declined)
                _svc.LogJob(_job);
            else if (_job.Status == TransferStatus.Interrupted)
                _svc.LogJob(_job);
            if (_job.Status == TransferStatus.Completed) { _manifest = null; _job.Trim(); }
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private void CloseAll()
    {
        foreach (var d in _disposables) try { d.Dispose(); } catch { }
        _disposables.Clear();
        _ctl = null;
    }

    private Task<(TcpClient Tcp, bool ByCall)> DialAsync(PeerEndpoint way, CancellationToken ct) =>
        Dialer.ConnectAsync(way, _svc.Ring != null ? _svc.CallAsync : null, _svc.IsHeard?.Invoke(way.DeviceId) == true, ct);

    private async Task<(ControlChannel Ctl, TcpClient Tcp, string Fingerprint)> OpenControlAsync(CancellationToken ct)
    {
        var (tcp, byCall) = await DialAsync(_peer, ct).ConfigureAwait(false);
        _disposables.Add(tcp);
        tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        _way = _peer with { Address = ((System.Net.IPEndPoint)tcp.Client.RemoteEndPoint!).Address, Others = null, ByCall = byCall };
        _job.PeerAddress = _way.Address.ToString();

        var (ssl, serverFp) = await _svc.AuthenticateClientAsync(tcp.GetStream(), _peer.Fingerprint, ct).ConfigureAwait(false);
        _job.PeerFingerprint = serverFp;
        var ctl = _ctl = new ControlChannel(ssl);

        string nonce = PairingCode.NewNonce();
        await ctl.SendAsync(new Msg { T = "hello", V = Proto.Version, Caps = Proto.Caps, DeviceId = _svc.Self.Id, Name = _svc.Self.Name, Os = _svc.Self.Os, Nonce = nonce }, ct).ConfigureAwait(false);
        var ack = await ctl.ReceiveAsync(TimeSpan.FromSeconds(10), ct, Proto.MaxPreAuthBytes).ConfigureAwait(false);
        if (ack.T != "hello_ack" || string.IsNullOrEmpty(ack.Nonce)) throw new InvalidDataException("Unexpected reply from the other PC.");
        _caps = ack.Caps;
        string theirs = ack.Nonce;
        if (_caps >= 2)
        {
            if (ack.Commit is not { Length: 64 }) throw new InvalidDataException("Unexpected reply from the other PC.");
            string mine = PairingCode.NewNonce();
            await ctl.SendAsync(new Msg { T = "reveal", Nonce = mine }, ct).ConfigureAwait(false);
            var reveal = await ctl.ReceiveAsync(TimeSpan.FromSeconds(10), ct, Proto.MaxPreAuthBytes).ConfigureAwait(false);
            if (reveal.T != "reveal" || reveal.Nonce == null || PairingCode.Commit(reveal.Nonce) != ack.Commit) throw new AuthenticationException("The other PC changed its number during the check. Nothing was sent.");
            nonce += mine; theirs += reveal.Nonce;
        }
        _job.HasOldCode = _caps < 2;
        _job.PairingCode = PairingCode.Format(PairingCode.Compute(_svc.Cert.Fingerprint, serverFp, nonce, theirs));
        return (ctl, tcp, serverFp);
    }

    private void Classify(Exception ex)
    {
        if (_userCancelled || _remoteCancelled) { _job.SetStatus(TransferStatus.Cancelled, _remoteCancelled ? "Cancelled by the other PC." : null); return; }
        if (_interrupted) { _job.SetStatus(TransferStatus.Interrupted, "Transfer Mode stopped - resume when it is active again."); return; }
        if (ex is AuthenticationException ae)
        { _job.SetStatus(TransferStatus.Failed, "Secure connection failed: " + (ae.InnerException?.Message ?? ae.Message)); return; }

        bool connectionLost = NetErrors.IsConnectionLoss(ex);
        if (_accepted && connectionLost)
            _job.SetStatus(TransferStatus.Interrupted, "Connection lost - press Resume to continue where it stopped.");
        else if (ex is OperationCanceledException)
            _job.SetStatus(TransferStatus.Cancelled);
        else
            _job.SetStatus(TransferStatus.Failed, ex.Message);
    }

    // ------------------------------------------------------------------------------------ manifest

    private List<FileEntry> BuildManifest(CancellationToken ct)
    {
        var m = Manifest.Build(_paths, n => { _job.Scanned = n; _job.Raise(); }, ct);
        _job.SetManifest(m.Files, m.Total, m.Title);
        return m.Files.Select(f => new FileEntry { Id = f.Id, Path = f.Path, Size = f.Size, MTimeTicks = f.MTimeTicks }).ToList();
    }

    private Dictionary<int, bool[]> ApplyResume(List<ResumeEntry>? entries, int chunkSize)
    {
        var map = new Dictionary<int, bool[]>();
        long resumed = 0;
        var byId = new Dictionary<int, ResumeEntry>();
        foreach (var e in entries ?? new()) byId[e.Id] = e;
        foreach (var f in _job.Files)
        {
            f.Status = FileStatus.Pending; f.FullyResumed = false; f.Error = null; f.CompletedUtc = null;
            int count = Bits.ChunkCount(f.Size, chunkSize);
            if (!byId.TryGetValue(f.Id, out var r)) continue;
            var done = r.Complete ? Enumerable.Repeat(true, count).ToArray() : Bits.Decode(r.Done, count);
            map[f.Id] = done;
            for (int i = 0; i < count; i++) if (done[i]) resumed += Bits.ChunkLength(f.Size, chunkSize, i);
            f.FullyResumed = count > 0 && done.All(x => x);
        }
        _job.ResumedBytes = resumed;
        _job.SetBytes(resumed);
        return map;
    }

    private async Task<SslStream> OpenDataConnectionAsync(int index, string sessionId, string token, string serverFp, CancellationToken ct)
    {
        var (tcp, _) = await DialAsync(_way, ct).ConfigureAwait(false);
        _disposables.Add(tcp);
        tcp.NoDelay = true; tcp.SendBufferSize = 1 << 20;
        var (ssl, _) = await _svc.AuthenticateClientAsync(tcp.GetStream(), serverFp, ct).ConfigureAwait(false);   // pinned to the control cert
        var c = new ControlChannel(ssl);
        await c.SendAsync(new Msg { T = "data_hello", SessionId = sessionId, Token = token, FileId = index }, ct).ConfigureAwait(false);
        var ok = await c.ReceiveAsync(TimeSpan.FromSeconds(10), ct, Proto.MaxPreAuthBytes).ConfigureAwait(false);
        if (ok.T != "ok") throw new InvalidDataException("The other PC refused the data connection.");
        return ssl;
    }

    // ------------------------------------------------------------------------------------ pipeline

    private async Task RunPipelineAsync(ControlChannel ctl, List<SslStream> data, Dictionary<int, bool[]> resume, int chunkSize, CancellationToken ct)
    {
        using var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pct = pipeCts.Token;
        var channel = Channel.CreateBounded<Chunk>(new BoundedChannelOptions(data.Count * 2) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? firstError = null;

        async Task Guard(Func<Task> body)
        {
            try { await body().ConfigureAwait(false); }
            catch (Exception) when (_allResolved && !_userCancelled) { }     // receiver hung up after the last result: fine
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref firstError, ex, null);
                try { pipeCts.Cancel(); } catch { }
            }
        }

        var tasks = new List<Task>
        {
            Guard(() => ControlLoopAsync(ctl, done, pipeCts, pct)),
            Guard(async () =>
            {
                try { await ReadFilesAsync(ctl, channel.Writer, resume, chunkSize, pct).ConfigureAwait(false); }
                catch (Exception ex) { channel.Writer.TryComplete(ex); throw; }
            }),
        };
        foreach (var s in data) tasks.Add(Guard(() => WorkerAsync(s, channel.Reader, pct)));

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (firstError != null)
        {
            if (_userCancelled || _remoteCancelled || _interrupted) throw new OperationCanceledException();
            ExceptionDispatchInfo.Capture(firstError).Throw();
        }
    }

    private async Task ReadFilesAsync(ControlChannel ctl, ChannelWriter<Chunk> writer, Dictionary<int, bool[]> resume, int chunkSize, CancellationToken ct)
    {
        foreach (var f in _job.Files)
        {
            if (f.Status == FileStatus.Skipped) continue;
            resume.TryGetValue(f.Id, out var done);
            await SendFileAsync(ctl, writer, f, done, chunkSize, ct).ConfigureAwait(false);
        }
        if (_finalResults == _job.Files.Count) { _allResolved = true; _again.Writer.TryComplete(); }
        // Stay available until every file has its FINAL result: the receiver may ask for single files again.
        await foreach (var f in _again.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            await SendFileAsync(ctl, writer, f, null, chunkSize, ct).ConfigureAwait(false);
        writer.Complete();
    }

    private async Task SendFileAsync(ControlChannel ctl, ChannelWriter<Chunk> writer, FileProgress f, bool[]? done, int chunkSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        f.Status = FileStatus.Transferring; f.StartedUtc = DateTime.UtcNow;
        _job.CurrentFile = f.Path;
        if (f.Size > 1 << 20) _job.Raise();                        // small files: the regular updates are enough
        long gone = 0;                                              // counted as transferred already
        try
        {
            int count = Bits.ChunkCount(f.Size, chunkSize);
            if (done != null) for (int i = 0; i < count; i++) if (done[i]) gone += Bits.ChunkLength(f.Size, chunkSize, i);

            using var handle = Open(f);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int idx = 0; idx < count; idx++)
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                int len = (int)Bits.ChunkLength(f.Size, chunkSize, idx);
                var buf = ArrayPool<byte>.Shared.Rent(len);
                try
                {
                    await ReadAsync(handle, f, buf, len, (long)idx * chunkSize, ct).ConfigureAwait(false);
                    hasher.AppendData(buf, 0, len);       // single pass: hash in order while chunks go out in parallel
                    if (done != null && done[idx]) { ArrayPool<byte>.Shared.Return(buf); continue; }   // receiver already has it
                    await writer.WriteAsync(new Chunk(f.Id, idx, buf, len), ct).ConfigureAwait(false);   // worker returns the buffer
                    gone += len;
                }
                catch { ArrayPool<byte>.Shared.Return(buf); throw; }
            }
            f.Sha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
        catch (FileProblem p)
        {
            // One file that another program has locked must not end a transfer of thousands.
            if (_caps < 1) throw new IOException($"'{f.Path}': {p.Message}");
            f.Error = p.Message; f.Status = FileStatus.Skipped;
            _job.AddBytes(f.Size - gone);
            await ctl.SendAsync(new Msg { T = "skip", FileId = f.Id, Error = p.Message }, ct).ConfigureAwait(false);
            return;
        }
        await ctl.SendAsync(new Msg { T = "filehash", FileId = f.Id, Sha256 = f.Sha256 }, ct).ConfigureAwait(false);
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle Open(FileProgress f)
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle? h = null;
        try
        {
            h = File.OpenHandle(f.FullPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (RandomAccess.GetLength(h) == f.Size) return h;
            h.Dispose();
            throw new FileProblem("changed while it was being sent");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            h?.Dispose();
            throw new FileProblem(ex is FileNotFoundException or DirectoryNotFoundException ? "no longer there" : ex is UnauthorizedAccessException ? "no permission to read it" : (ex.HResult & 0xFFFF) is 32 or 33 ? "in use by another program" : ex.Message);
        }
    }

    private static async Task ReadAsync(Microsoft.Win32.SafeHandles.SafeFileHandle handle, FileProgress f, byte[] buf, int len, long at, CancellationToken ct)
    {
        try
        {
            for (int got = 0; got < len;)
            {
                int n = await RandomAccess.ReadAsync(handle, buf.AsMemory(got, len - got), at + got, ct).ConfigureAwait(false);
                if (n == 0) throw new FileProblem("changed while it was being sent");
                got += n;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new FileProblem("cannot be read"); }
    }

    private async Task WorkerAsync(SslStream data, ChannelReader<Chunk> reader, CancellationToken ct)
    {
        var hdr = new byte[Proto.DataHeaderSize];
        await foreach (var c in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(0), c.FileId);
                BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(4), c.Index);
                BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(8), c.Length);
                await data.WriteAsync(hdr, ct).ConfigureAwait(false);
                await data.WriteAsync(c.Buffer.AsMemory(0, c.Length), ct).ConfigureAwait(false);
                _job.AddBytes(c.Length);
            }
            finally { ArrayPool<byte>.Shared.Return(c.Buffer); }
        }
        // End-of-stream marker, then flush so the receiver sees everything.
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(0), -1);
        hdr.AsSpan(4).Clear();
        await data.WriteAsync(hdr, ct).ConfigureAwait(false);
        await data.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task ControlLoopAsync(ControlChannel ctl, TaskCompletionSource<bool> done, CancellationTokenSource pipeCts, CancellationToken ct)
    {
        while (true)
        {
            var m = await ctl.ReceiveAsync(ct).ConfigureAwait(false);
            switch (m.T)
            {
                case "fileresult":
                {
                    if ((uint)m.FileId >= (uint)_job.Files.Count) throw new InvalidDataException("Bad file id from receiver.");
                    var f = _job.Files[m.FileId];
                    f.CompletedUtc = DateTime.UtcNow;
                    bool skipped = !m.Ok && m.Reason == "skipped" && f.Status == FileStatus.Skipped;      // the answer to our own "skip"
                    if (!skipped)
                    {
                        f.Status = m.Ok ? FileStatus.Verified : m.Reason == "io" ? FileStatus.Failed : FileStatus.HashMismatch;
                        f.Error = m.Ok ? null : m.Error;
                    }
                    _svc.LogFile(_job, f, m.Ok ? "OK" : m.Retry || skipped ? "Warning" : "Error");
                    if (m.Retry && !m.Ok)
                    {
                        f.Status = FileStatus.Pending; f.FullyResumed = false;
                        _job.AddBytes(-f.Size);
                        _again.Writer.TryWrite(f);
                    }
                    else if (++_finalResults == _job.Files.Count) { _allResolved = true; _again.Writer.TryComplete(); }
                    if (_job.FileCount <= 2000) _job.Raise();          // the regular updates are enough for big folders
                    break;
                }
                case "pause": _gate.Pause(); _job.SetStatus(TransferStatus.Paused); break;
                case "resume": _gate.Resume(); _job.SetStatus(TransferStatus.Transferring); break;
                case "cancel": _remoteCancelled = true; pipeCts.Cancel(); throw new OperationCanceledException();
                case "error": throw new PeerReportedException(m.Error ?? "The other PC reported an error.");
                case "done": done.TrySetResult(m.Ok); return;
            }
        }
    }
}
