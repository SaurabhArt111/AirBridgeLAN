using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace AirBridge.Core.Transfer;

/// <summary>
/// Receiver side of one transfer. Chunks arrive out of order on N data connections and are written at their absolute
/// offset into "name.ext.abpart". Completed-chunk bitmaps are flushed to "name.ext.abstate" every 2 s, so Pause, a lost
/// cable or a crash resumes where it stopped. A file only gets its real name after its SHA-256 matches the sender's.
/// </summary>
internal sealed class ReceiveSession
{
    private sealed class RecvFile
    {
        public required FileEntry Entry { get; init; }
        public string RequestedPath = "", FinalPath = "", PartPath = "", StatePath = "";
        public int ChunkCount;
        public bool[] Done = Array.Empty<bool>();
        public int DoneCount;
        public bool AlreadyPresent;
        public string? ExpectedHash;
        public bool Finalizing;
        public bool Dirty;
        public SafeFileHandle? Handle;
        public int Attempts;
        /// <summary>Why this file is left out from the start.</summary>
        public string? Skip;
        /// <summary>Saving a part of it failed; the file is judged when it is complete.</summary>
        public string? WriteError;
        public readonly object Lock = new();
        /// <summary>Held while the file is flushed for the resume state or closed for verification - never both at once.
        /// (An in-flight flush keeps the exclusive handle open; verifying at that moment failed with a sharing violation.)
        /// Order: IoLock first, then Lock.</summary>
        public readonly object IoLock = new();
    }

    private sealed class StateFile
    {
        public string SenderId { get; set; } = "";
        public long Size { get; set; }
        public long MTimeTicks { get; set; }
        public int ChunkSize { get; set; }
        public string FinalPath { get; set; } = "";
        public string Done { get; set; } = "";
    }

    private readonly FileTransferService _svc;
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly ControlChannel _ctl;
    private readonly string _peerFp;
    private readonly IPEndPoint _remote;
    private readonly Msg _hello;
    private readonly TransferJob _job = new() { Direction = TransferDirection.Receive };
    private readonly CancellationTokenSource _cts = new();
    private readonly List<IDisposable> _disposables = new();
    private readonly List<Task> _dataTasks = new();

    private RecvFile[] _files = Array.Empty<RecvFile>();
    private string _sessionId = "", _token = "";
    private int _chunkSize;
    private int _resolved;                 // files with a verification result
    private int _failedFiles;
    private int _doneSent;
    private volatile bool _discardState;     // cancelled: never write resume state again
    private bool _senderCanRetry;
    private const int MaxAttempts = 3;
    private readonly Channel<RecvFile> _verifyQueue = Channel.CreateUnbounded<RecvFile>();
    private readonly SemaphoreSlim _oneBigFile = new(1, 1);
    private readonly TaskCompletionSource _allDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _userCancelled, _remoteCancelled, _interrupted, _finishedOk;
    private Exception? _dataError;          // first failure on any data connection (the real cause behind a later cancellation)

    public ReceiveSession(FileTransferService svc, TcpClient tcp, SslStream ssl, ControlChannel ctl, string peerFp, IPEndPoint remote, Msg hello)
    {
        _svc = svc; _tcp = tcp; _ssl = ssl; _ctl = ctl; _peerFp = peerFp; _remote = remote; _hello = hello;
        _job.PeerName = Clean(hello.Name, 64, remote.Address.ToString());
        _job.PeerAddress = remote.Address.ToString();
        _job.PeerDeviceId = Clean(hello.DeviceId, 64, "");
        _job.PeerFingerprint = peerFp;
        _job.PauseHook = PauseAsync;
        _job.ResumeHook = ResumeAsync;
        _job.CancelHook = CancelAsync;
        _job.InterruptHook = () => { _interrupted = true; try { _cts.Cancel(); } catch { } };
    }

    private static string Clean(string? s, int max, string fallback)
    {
        s = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length == 0 ? fallback : s.Length <= max ? s : s[..max];
    }

    // ------------------------------------------------------------------------------------ user commands

    private async Task PauseAsync()
    {
        if (_job.Status != TransferStatus.Transferring) return;
        _job.SetStatus(TransferStatus.Paused);
        await TrySend(new Msg { T = "pause" }).ConfigureAwait(false);       // the sender stops pushing chunks
    }

    private async Task ResumeAsync()
    {
        if (_job.Status != TransferStatus.Paused) return;
        _job.SetStatus(TransferStatus.Transferring);
        await TrySend(new Msg { T = "resume" }).ConfigureAwait(false);
    }

    private async Task CancelAsync()
    {
        if (_job.IsFinished) return;
        _userCancelled = true;
        await TrySend(new Msg { T = "cancel" }).ConfigureAwait(false);
        try { _cts.Cancel(); } catch { }
    }

    private async Task TrySend(Msg m)
    {
        try { await _ctl.SendAsync(m, CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    internal bool ValidateDataHello(string? token, string clientFp) =>
        token != null && token.Length == _token.Length &&
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(token), System.Text.Encoding.ASCII.GetBytes(_token)) &&
        string.Equals(clientFp, _peerFp, StringComparison.OrdinalIgnoreCase);        // same device as the control connection

    // ------------------------------------------------------------------------------------ main flow

    public async Task RunAsync(CancellationToken serviceCt)
    {
        using var reg = serviceCt.Register(() => { _interrupted = true; try { _cts.Cancel(); } catch { } });
        var ct = _cts.Token;
        bool registered = false;
        try
        {
            if (_hello.V != Proto.Version || string.IsNullOrEmpty(_hello.Nonce) || _hello.Nonce.Length > 64)
                throw new InvalidDataException("Unsupported protocol version.");

            string nonceS = _hello.Nonce, nonceR = PairingCode.NewNonce(), second = PairingCode.NewNonce();
            bool twoStep = _hello.Caps >= 2;
            await _ctl.SendAsync(new Msg { T = "hello_ack", V = Proto.Version, Caps = Proto.Caps, DeviceId = _svc.Self.Id, Name = _svc.Self.Name, Os = _svc.Self.Os, Nonce = nonceR, Commit = twoStep ? PairingCode.Commit(second) : null }, ct).ConfigureAwait(false);
            if (twoStep)
            {
                var reveal = await _ctl.ReceiveAsync(TimeSpan.FromSeconds(15), ct, Proto.MaxPreAuthBytes).ConfigureAwait(false);
                if (reveal.T != "reveal" || reveal.Nonce is not { Length: > 0 and <= 64 }) throw new InvalidDataException("Unexpected message during the check.");
                await _ctl.SendAsync(new Msg { T = "reveal", Nonce = second }, ct).ConfigureAwait(false);
                nonceS += reveal.Nonce; nonceR += second;
            }
            string code = PairingCode.Format(PairingCode.Compute(_svc.Cert.Fingerprint, _peerFp, nonceS, nonceR));
            _job.PairingCode = code; _job.HasOldCode = !twoStep;

            var list = new List<FileEntry>();
            Msg req;
            for (int waits = 0; ;)
            {
                req = await _ctl.ReceiveAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (req.T == "wait" && ++waits < 1000) { _svc.TouchActivity(); continue; }        // the sender reads a big folder
                if (req.T != "files" || req.Files == null) break;
                list.AddRange(req.Files);
                if (list.Count > Proto.MaxFiles) throw new InvalidDataException("Invalid transfer request.");
            }
            if (req.Files == null) req.Files = list; else if (list.Count > 0) throw new InvalidDataException("Invalid transfer request.");
            if (req.T != "request" || req.Files == null || req.Files.Count == 0 || req.Files.Count > Proto.MaxFiles)
                throw new InvalidDataException("Invalid transfer request.");

            _chunkSize = Math.Clamp(req.ChunkSize, 256 * 1024, 32 * 1024 * 1024);
            int streams = Math.Clamp(req.Streams, 1, 16);
            _senderCanRetry = req.CanRetry;
            if (LinkInfo.FindByLocalAddress(((IPEndPoint)_tcp.Client.LocalEndPoint!).Address) is { } nic) _job.LinkText = LinkInfo.Describe(nic);

            // Validate the manifest BEFORE the user is even asked.
            string root = _svc.Settings.Current.DownloadFolder;
            Directory.CreateDirectory(root);
            string? invalid = PrepareFiles(req.Files, root);
            long total = req.Files.Sum(f => f.Size);
            var items = IncomingItem.Summarize(req.Files.Select(f => (f.Path, f.Size)));
            _job.SetManifest(_files.Select(f => new FileProgress { Id = f.Entry.Id, Path = f.Entry.Path, Size = f.Entry.Size }).ToList(), total,
                TitleOf(items, req.Files.Count));
            foreach (var f in _files.Where(f => f.Skip != null)) { _job.Files[f.Entry.Id].Status = FileStatus.Skipped; _job.Files[f.Entry.Id].Error = f.Skip; }
            _resolved = _files.Count(f => f.Skip != null);
            _svc.Register(_job);
            registered = true;
            _job.SetStatus(TransferStatus.WaitingForAccept);

            if (invalid == null && _resolved == _files.Length) invalid = "None of the file names can be used on the receiving PC.";
            if (invalid != null) { await Decline(invalid, ct).ConfigureAwait(false); return; }
            string from = _svc.Settings.Current.ReceiveFrom;
            if (from == "Nobody" || from == "Trusted" && !_svc.Audit.IsTrusted(_peerFp))
            {
                await Decline(from == "Nobody" ? "The receiving PC does not accept files right now." : "The receiving PC accepts files from remembered devices only.", ct).ConfigureAwait(false);
                return;
            }

            long resumed = _files.Sum(f => f.Skip != null ? f.Entry.Size : ChunksBytes(f));
            _job.ResumedBytes = resumed; _job.SetBytes(resumed);
            foreach (var f in _files.Where(f => f.AlreadyPresent)) _job.Files[f.Entry.Id].FullyResumed = true;

            // Disk space (the partially received data is already on disk, so only the remainder is needed).
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
                if (drive.AvailableFreeSpace < total - resumed + 64L * 1024 * 1024) { await Decline("Not enough free disk space on the receiving PC.", ct).ConfigureAwait(false); return; }
            }
            catch { /* network share or exotic path: let the OS complain later */ }

            // ---- pairing prompt ------------------------------------------------------------------------------
            bool trusted = _svc.IsTrusted(_peerFp);
            ApprovalResult decision;
            if (trusted) { decision = new ApprovalResult(true); _job.AcceptedAlways = true; }
            else
            {
                var handler = _svc.ApprovalHandler;
                if (handler == null) { await Decline("The receiving PC has no window open to accept transfers.", ct).ConfigureAwait(false); return; }
                var request = new IncomingTransferRequest
                {
                    Job = _job, PeerName = _job.PeerName, PeerOs = Clean(_hello.Os, 64, ""), PeerAddress = _job.PeerAddress,
                    PeerMac = ArpHelper.TryResolveMac(_remote.Address), Fingerprint = _peerFp, PairingCode = code,
                    FileCount = req.Files.Count, TotalBytes = total, PeerIsTrusted = false,
                    SampleNames = req.Files.Take(5).Select(f => f.Path).ToList(), Items = items,
                };
                _job.PeerMac = request.PeerMac;
                try { decision = await handler(request).WaitAsync(TimeSpan.FromMinutes(2), ct).ConfigureAwait(false); }
                catch (TimeoutException) { decision = new ApprovalResult(false); }
            }

            var record = new PeerRecord
            {
                DeviceId = _job.PeerDeviceId ?? "", Hostname = _job.PeerName, Ip = _job.PeerAddress, Mac = _job.PeerMac,
                Os = Clean(_hello.Os, 64, ""), Fingerprint = _peerFp,
            };
            if (decision is { Accepted: true, RememberDevice: true }) _svc.Audit.Trust(record); else _svc.Audit.UpsertPeer(record);
            if (!decision.Accepted)
            {
                _svc.Audit.Log(new AuditEntry { Category = AuditCategory.Security, Action = "PairingDeclined", Status = "Warning",
                    Summary = $"Incoming transfer from {_job.PeerName} ({_job.PeerAddress}) declined; code {code}.", PeerName = _job.PeerName, PeerIp = _job.PeerAddress, PeerMac = _job.PeerMac });
                await Decline("The receiver declined the transfer.", ct).ConfigureAwait(false);
                return;
            }
            _svc.Audit.Log(new AuditEntry { Category = AuditCategory.Security, Action = "PairingAccepted",
                Summary = $"Accepted transfer from {_job.PeerName} ({_job.PeerAddress}); code {code}{(trusted ? " (trusted device)" : "")}{(decision.RememberDevice ? "; device remembered" : "")}.",
                PeerName = _job.PeerName, PeerIp = _job.PeerAddress, PeerMac = _job.PeerMac, PeerDeviceId = _job.PeerDeviceId });

            // ---- accept --------------------------------------------------------------------------------------
            _sessionId = Guid.NewGuid().ToString("N");
            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            _svc.RegisterReceive(_sessionId, this);
            // Verification runs beside the network, so reading a big file back never stalls the incoming data.
            for (int i = 0, n = Math.Clamp(Environment.ProcessorCount / 4, 2, 4); i < n; i++)
            {
                // Several small files are checked at a time; big ones one after another (a hard disk would only seek otherwise).
                var v = Task.WhenAll(Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount / 2, 2, 6)).Select(_ => Task.Run(() => VerifyLoopAsync(ct))));
                lock (_dataTasks) _dataTasks.Add(v);
            }
            var resume = _files.Where(f => f.DoneCount > 0).Select(f => new ResumeEntry
            {
                Id = f.Entry.Id, Complete = f.DoneCount == f.ChunkCount && f.ChunkCount > 0, Done = f.DoneCount == f.ChunkCount && f.ChunkCount > 0 && _hello.Caps >= 1 ? null : Bits.Encode(f.Done),
            }).ToList();
            await _ctl.SendAsync(new Msg { T = "accept", SessionId = _sessionId, Token = _token, Streams = streams, ChunkSize = _chunkSize, Resume = resume,
                Skip = _resolved == 0 ? null : _files.Where(f => f.Skip != null).Select(f => new SkipEntry { Id = f.Entry.Id, Reason = f.Skip! }).ToList() }, ct).ConfigureAwait(false);

            _job.SetStatus(TransferStatus.Transferring);
            var saver = Task.Run(() => SaveStateLoopAsync(ct));

            // Runs until the sender drops/cancels (throws) - or until the finalizer has verified every file and sent "done".
            var control = ControlLoopAsync(ct);
            if (await Task.WhenAny(control, _allDone.Task).ConfigureAwait(false) == control) await control.ConfigureAwait(false);
            _finishedOk = true;
            if (req.IsText && _files.Length == 1 && _files[0].Entry.Size <= 1 << 20 && _job.Status == TransferStatus.Completed)
                try { _svc.RaiseText(_job.PeerName, File.ReadAllText(_files[0].FinalPath)); } catch (IOException) { }
            _cts.Cancel();
            await Task.WhenAny(saver, Task.Delay(1000)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await OnFailureAsync(ex).ConfigureAwait(false);
        }
        finally
        {
            if (_sessionId.Length > 0) _svc.UnregisterReceive(_sessionId);
            try { _cts.Cancel(); } catch { }
            Task[] dt; lock (_dataTasks) dt = _dataTasks.ToArray();
            try { await Task.WhenAny(Task.WhenAll(dt), Task.Delay(1500)).ConfigureAwait(false); } catch { }
            PersistAllState();
            CloseHandles();
            try { _tcp.Dispose(); } catch { }
            foreach (var d in _disposables) try { d.Dispose(); } catch { }
            if (registered) { if (_job.IsFinished || _job.Status == TransferStatus.Interrupted) _svc.LogJob(_job); }
            if (_job.Status == TransferStatus.Completed) { _files = Array.Empty<RecvFile>(); _job.Trim(); }
        }
    }

    private async Task Decline(string reason, CancellationToken ct)
    {
        try { await _ctl.SendAsync(new Msg { T = "decline", Reason = reason }, ct).ConfigureAwait(false); } catch { }
        _job.SetStatus(TransferStatus.Declined, reason);
    }

    private async Task OnFailureAsync(Exception ex)
    {
        if (_finishedOk) return;
        if (_dataError != null && ex is OperationCanceledException) ex = _dataError;
        if (_userCancelled || _remoteCancelled)
        {
            DeletePartials();
            _job.SetStatus(TransferStatus.Cancelled, _remoteCancelled ? "Cancelled by the sending PC." : null);
        }
        else if (_interrupted)
            _job.SetStatus(TransferStatus.Interrupted, "Transfer Mode stopped - ask the sender to resume.");
        else if (_job.Status is TransferStatus.Declined) { }
        else if (NetErrors.IsConnectionLoss(ex))
            _job.SetStatus(TransferStatus.Interrupted, "Connection lost - the sender can resume this transfer.");
        else
        {
            _job.SetStatus(TransferStatus.Failed, ex.Message);
            await TrySend(new Msg { T = "error", Error = "receiver failed: " + ex.Message }).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------------------------ manifest / resume prep

    /// <summary>Resolves safe destination paths and resume state for every file. Returns an error text when the manifest is unacceptable.</summary>
    private string? PrepareFiles(List<FileEntry> entries, string root)
    {
        var files = new RecvFile[entries.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Id != i || e.Size < 0) return "Invalid file list.";
            string? requested = SafePath.Resolve(root, _svc.Settings.Current.SortReceived ? ReceivedFolder.Sorted(e.Path) : e.Path);
            string? problem = requested == null ? $"Unsafe or invalid file name rejected: {Truncate(e.Path)}" : !seen.Add(requested) ? $"Duplicate file name in the list: {Truncate(e.Path)}" : null;
            if (problem != null && _hello.Caps < 1) return problem;
            if (problem != null)
            {
                // The sender understands that single files are left out.
                files[i] = new RecvFile { Entry = e, Skip = requested == null ? "name not possible here" : "same name twice", Finalizing = true, ChunkCount = Bits.ChunkCount(e.Size, _chunkSize), Done = Array.Empty<bool>() };
                continue;
            }

            e.MTimeTicks = Math.Clamp(e.MTimeTicks, DateTime.MinValue.Ticks + TimeSpan.TicksPerDay, DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay);
            var f = new RecvFile { Entry = e, RequestedPath = requested!, StatePath = requested + ".abstate", ChunkCount = Bits.ChunkCount(e.Size, _chunkSize) };
            f.Done = new bool[f.ChunkCount];

            if (File.Exists(requested) && new FileInfo(requested) is { } fi && fi.Length == e.Size && fi.LastWriteTimeUtc.Ticks == e.MTimeTicks)
            {
                // Same size + timestamp as a finished earlier transfer: don't re-send, the hash check will confirm it.
                f.AlreadyPresent = true; f.FinalPath = requested; Array.Fill(f.Done, true); f.DoneCount = f.ChunkCount;
            }
            else if (TryLoadState(f, out var st))
            {
                f.FinalPath = st.FinalPath; f.PartPath = st.FinalPath + ".abpart";
                f.Done = Bits.Decode(st.Done, f.ChunkCount); f.DoneCount = f.Done.Count(x => x);
            }
            else
            {
                f.FinalPath = SafePath.UniqueName(requested!); f.PartPath = f.FinalPath + ".abpart";
            }
            files[i] = f;
        }
        _files = files;
        return null;
    }

    private bool TryLoadState(RecvFile f, out StateFile st)
    {
        st = null!;
        try
        {
            if (!File.Exists(f.StatePath)) return false;
            var s = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(f.StatePath));
            if (s == null || s.SenderId != (_hello.DeviceId ?? "") || s.Size != f.Entry.Size || s.MTimeTicks != f.Entry.MTimeTicks || s.ChunkSize != _chunkSize) return false;
            // The state file lives in a user-writable folder: re-validate the path it names.
            string root = Path.GetFullPath(_svc.Settings.Current.DownloadFolder);
            if (!Path.GetFullPath(s.FinalPath).StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            if (f.ChunkCount > 0)
            {
                // A preallocated file's Length only covers what was written so far, so check that the part file reaches
                // at least the end of the last chunk the state claims is done (otherwise the state is stale: start over).
                string part = s.FinalPath + ".abpart";
                if (!File.Exists(part)) return false;
                var done = Bits.Decode(s.Done, f.ChunkCount);
                int last = Array.FindLastIndex(done, x => x);
                if (last >= 0 && new FileInfo(part).Length < (long)last * _chunkSize + Bits.ChunkLength(f.Entry.Size, _chunkSize, last)) return false;
            }
            st = s;
            return true;
        }
        catch { return false; }
    }

    private long ChunksBytes(RecvFile f)
    {
        long b = 0;
        for (int i = 0; i < f.ChunkCount; i++) if (f.Done[i]) b += Bits.ChunkLength(f.Entry.Size, _chunkSize, i);
        return b;
    }

    private static string Truncate(string s) => s.Length <= 60 ? s : s[..60] + "…";

    // ------------------------------------------------------------------------------------ control loop

    private async Task ControlLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            var m = await _ctl.ReceiveAsync(ct).ConfigureAwait(false);
            switch (m.T)
            {
                case "filehash":
                {
                    if ((uint)m.FileId >= (uint)_files.Length || string.IsNullOrEmpty(m.Sha256) || m.Sha256.Length != 64) throw new InvalidDataException("Bad file hash message.");
                    var f = _files[m.FileId];
                    lock (f.Lock) f.ExpectedHash = m.Sha256.ToLowerInvariant();
                    TryFinalize(f);
                    break;
                }
                case "skip":
                    if ((uint)m.FileId >= (uint)_files.Length) throw new InvalidDataException("Bad skip message.");
                    await SkipAsync(_files[m.FileId], Clean(m.Error, 120, "cannot be read")).ConfigureAwait(false);
                    break;
                case "pause": _job.SetStatus(TransferStatus.Paused); break;
                case "resume": _job.SetStatus(TransferStatus.Transferring); break;
                case "cancel": _remoteCancelled = true; throw new OperationCanceledException();
                case "error": throw new PeerReportedException(m.Error ?? "The sender reported an error.");
            }
        }
    }

    private static string TitleOf(IReadOnlyList<IncomingItem> items, int files) =>
        items.Count != 1 ? $"{files:N0} files" : items[0].IsFolder ? $"{items[0].Name} ({files:N0} file{(files == 1 ? "" : "s")})" : items[0].Name;

    /// <summary>The sender cannot read this file: remove what has arrived of it and go on.</summary>
    private async Task SkipAsync(RecvFile f, string why)
    {
        long have;
        lock (f.IoLock) lock (f.Lock)
        {
            if (f.Finalizing) return;
            f.Finalizing = true; f.Dirty = false;
            have = ChunksBytes(f);
            try { f.Handle?.Dispose(); } catch { }
            f.Handle = null;
            if (!f.AlreadyPresent) { try { File.Delete(f.PartPath); } catch { } try { File.Delete(f.StatePath); } catch { } }
        }
        var prog = _job.Files[f.Entry.Id];
        prog.Status = FileStatus.Skipped; prog.Error = why; prog.CompletedUtc = DateTime.UtcNow;
        _job.AddBytes(f.Entry.Size - have);
        _svc.LogFile(_job, prog, "Warning");
        await TrySend(new Msg { T = "fileresult", FileId = f.Entry.Id, Ok = false, Reason = "skipped", Error = why }).ConfigureAwait(false);
        Interlocked.Increment(ref _resolved);
        await CompleteIfDoneAsync().ConfigureAwait(false);
    }

    /// <summary>Called after every file result. Exactly one caller sees "all files resolved" and sends "done".</summary>
    private async Task CompleteIfDoneAsync()
    {
        if (Volatile.Read(ref _resolved) != _files.Length) return;
        if (Interlocked.Exchange(ref _doneSent, 1) == 1) return;
        bool ok = Volatile.Read(ref _failedFiles) == 0 && _job.Files.Any(x => x.Status == FileStatus.Verified);
        if (ok) _job.NoteSkipped();
        await TrySend(new Msg { T = "done", Ok = ok }).ConfigureAwait(false);
        _job.SetStatus(ok ? TransferStatus.Completed : TransferStatus.Failed, ok ? null : _job.FailureText());
        _allDone.TrySetResult();
    }

    // ------------------------------------------------------------------------------------ data connections

    internal Task RunDataStreamAsync(SslStream data, TcpClient tcp)
    {
        _disposables.Add(tcp);
        var t = Task.Run(async () =>
        {
            try { await DataLoopAsync(data, _cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (!_finishedOk)
            {
                // Any data-path failure takes the session down (and keeps resume state).
                if (!_cts.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref _dataError, ex, null);
                    if (!NetErrors.IsConnectionLoss(ex)) _ = TrySend(new Msg { T = "error", Error = "receiver error: " + ex.Message });
                    try { _cts.Cancel(); } catch { }
                }
            }
        });
        lock (_dataTasks) _dataTasks.Add(t);
        return t;
    }

    private async Task DataLoopAsync(SslStream s, CancellationToken ct)
    {
        var hdr = new byte[Proto.DataHeaderSize];
        while (true)
        {
            await s.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
            int fid = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(0));
            if (fid == -1) return;
            int idx = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(4));
            int len = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(8));

            if ((uint)fid >= (uint)_files.Length) throw new InvalidDataException("Chunk for an unknown file.");
            var f = _files[fid];
            if (f.AlreadyPresent || (uint)idx >= (uint)f.ChunkCount || len != Bits.ChunkLength(f.Entry.Size, _chunkSize, idx))
                throw new InvalidDataException("Chunk with invalid index or length.");

            var buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                await s.ReadExactlyAsync(buf.AsMemory(0, len), ct).ConfigureAwait(false);
                await WriteChunkAsync(f, idx, buf, len, ct).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
        }
    }

    /// <summary>New file: create + preallocate (less fragmentation, fails early when the disk is full). Resumed file: reopen as is.</summary>
    private static SafeFileHandle OpenPartFile(RecvFile f)
    {
        if (File.Exists(f.PartPath))
        {
            var existing = File.OpenHandle(f.PartPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous);
            if (RandomAccess.GetLength(existing) != f.Entry.Size) RandomAccess.SetLength(existing, f.Entry.Size);
            return existing;
        }
        SafeFileHandle New() => File.OpenHandle(f.PartPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous, f.Entry.Size);
        try { return New(); }
        catch (DirectoryNotFoundException) { Directory.CreateDirectory(Path.GetDirectoryName(f.PartPath)!); return New(); }
    }

    private async Task WriteChunkAsync(RecvFile f, int idx, byte[] buf, int len, CancellationToken ct)
    {
        try
        {
            SafeFileHandle h;
            lock (f.Lock)
            {
                if (f.Finalizing || _discardState) return;           // cancelled: do not create the partial file again
                h = f.Handle ??= OpenPartFile(f);
            }
            await RandomAccess.WriteAsync(h, buf.AsMemory(0, len), (long)idx * _chunkSize, ct).ConfigureAwait(false);
            if (f.ChunkCount == 1) lock (f.Lock) { f.Handle?.Dispose(); f.Handle = null; }     // thousands of small files must not stay open until it is their turn to be checked
        }
        catch (ObjectDisposedException) when (f.Finalizing) { return; }            // left out in this very moment
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !IsDiskFull(ex) && !ct.IsCancellationRequested)
        {
            // An antivirus or a protected folder refuses this one file: note it and let the others arrive.
            f.WriteError ??= ex.Message;
        }

        bool fresh;
        lock (f.Lock)
        {
            fresh = !f.Done[idx];
            if (fresh) { f.Done[idx] = true; f.DoneCount++; f.Dirty = true; }
        }
        if (!fresh) return;
        _job.AddBytes(len);
        _job.CurrentFile = f.Entry.Path;
        _job.Files[f.Entry.Id].Status = FileStatus.Transferring;
        _job.Files[f.Entry.Id].StartedUtc ??= DateTime.UtcNow;
        TryFinalize(f);
    }

    private static bool IsDiskFull(Exception ex) => (ex.HResult & 0xFFFF) is 112 or 39 || !OperatingSystem.IsWindows() && ex.HResult == 28;

    // ------------------------------------------------------------------------------------ verification

    private void TryFinalize(RecvFile f)
    {
        lock (f.Lock)
        {
            if (f.Finalizing || f.DoneCount < f.ChunkCount || f.ExpectedHash == null) return;
            f.Finalizing = true;
        }
        _verifyQueue.Writer.TryWrite(f);
    }

    private async Task VerifyLoopAsync(CancellationToken ct)
    {
        try { await foreach (var f in _verifyQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                bool big = f.Entry.Size > 16 << 20;
                if (big) await _oneBigFile.WaitAsync(ct).ConfigureAwait(false);
                try { await FinalizeFileAsync(f).ConfigureAwait(false); }
                finally { if (big) _oneBigFile.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        // Anything still queued was fully received but not verified: keep its resume state.
        while (_verifyQueue.Reader.TryRead(out var f)) lock (f.Lock) { f.Finalizing = false; f.Dirty = true; }
    }

    /// <summary>Antivirus, the search indexer or a preview pane can hold a brand-new file for a moment. Wait instead of failing.</summary>
    private static async Task<T> WhenUnlockedAsync<T>(Func<T> action, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (Exception ex) when (attempt < 20 && (ex.GetType() == typeof(IOException) || ex is UnauthorizedAccessException))
            { await Task.Delay(Math.Min(100 * (attempt + 1), 500), ct).ConfigureAwait(false); }
        }
    }

    /// <summary>Forget everything about a file that did not verify, so the sender can send it again.</summary>
    private void ResetForResend(RecvFile f)
    {
        lock (f.IoLock) lock (f.Lock)
        {
            try { f.Handle?.Dispose(); } catch { }
            f.Handle = null;
            if (f.AlreadyPresent) lock (_verifyQueue) _job.ResumedBytes -= f.Entry.Size;
            else { try { File.Delete(f.PartPath); } catch { } }
            f.AlreadyPresent = false;
            f.FinalPath = SafePath.UniqueName(f.RequestedPath); f.PartPath = f.FinalPath + ".abpart";
            Array.Clear(f.Done); f.DoneCount = 0; f.ExpectedHash = null; f.Dirty = false; f.WriteError = null;
            f.Finalizing = false;
        }
        _job.AddBytes(-f.Entry.Size);
    }

    private async Task FinalizeFileAsync(RecvFile f)
    {
        var prog = _job.Files[f.Entry.Id];
        prog.StartedUtc ??= DateTime.UtcNow;
        prog.Status = FileStatus.Verifying; if (f.ChunkCount > 1) _job.Raise();
        bool ok = false; string actual = "", reason = "mismatch";
        string? error = null;
        f.Attempts++;
        try
        {
            lock (f.IoLock) lock (f.Lock)
            {
                // Forcing every small file to the disk one by one would make folders with many files several times slower.
                if (f.Handle != null) { if (f.ChunkCount > 1) try { RandomAccess.FlushToDisk(f.Handle); } catch { } f.Handle.Dispose(); f.Handle = null; }
            }
            if (f.WriteError != null) { try { File.Delete(f.PartPath); } catch { } throw new IOException(f.WriteError); }
            string path = f.AlreadyPresent ? f.FinalPath : f.PartPath;
            if (!f.AlreadyPresent && f.Entry.Size == 0 && !File.Exists(path)) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.Create(path).Dispose(); }

            await using (var fs = await WhenUnlockedAsync(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, (int)Math.Clamp(f.Entry.Size, 4096, 1 << 20), FileOptions.SequentialScan | FileOptions.Asynchronous), _cts.Token).ConfigureAwait(false))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, _cts.Token).ConfigureAwait(false)).ToLowerInvariant();
            ok = actual == f.ExpectedHash;

            if (!f.AlreadyPresent)
            {
                if (ok)
                {
                    if (_svc.Settings.Current.MarkReceived) DownloadMark.Set(f.PartPath);       // before the file gets its real name
                    await WhenUnlockedAsync(() => { File.Move(f.PartPath, f.FinalPath, overwrite: false); return true; }, _cts.Token).ConfigureAwait(false);
                    // The content is verified and in place; a refused timestamp must not turn that into a failure.
                    try { File.SetLastWriteTimeUtc(f.FinalPath, new DateTime(f.Entry.MTimeTicks, DateTimeKind.Utc)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                else { try { File.Delete(f.PartPath); } catch { } }      // corrupt data must never be kept for "resume"
                try { File.Delete(f.StatePath); } catch { }
            }
        }
        catch (OperationCanceledException) { lock (f.Lock) { f.Finalizing = false; f.Dirty = true; } throw; }
        catch (Exception ex) { ok = false; reason = "io"; error = "could not be saved or checked on the receiving PC: " + ex.Message; }
        if (!ok) error ??= "SHA-256 does not match the original";

        prog.Sha256 = ok ? actual : f.ExpectedHash;
        prog.Status = ok ? FileStatus.Verified : reason == "io" ? FileStatus.Failed : FileStatus.HashMismatch;
        prog.Error = ok ? null : error;
        prog.CompletedUtc = DateTime.UtcNow;
        if (!ok && _senderCanRetry && f.Attempts < MaxAttempts)
        {
            _svc.LogFile(_job, prog, "Warning");
            prog.Status = FileStatus.Pending; prog.FullyResumed = false;
            ResetForResend(f);           // BEFORE the message: the sender may answer immediately
            await TrySend(new Msg { T = "fileresult", FileId = f.Entry.Id, Ok = false, Retry = true, Reason = reason, Error = error }).ConfigureAwait(false);
            _job.Raise();
            return;                      // not resolved yet
        }
        if (!ok) Interlocked.Increment(ref _failedFiles);
        _svc.LogFile(_job, prog, ok ? "OK" : "Error");
        await TrySend(new Msg { T = "fileresult", FileId = f.Entry.Id, Ok = ok, Sha256 = ok ? actual : null, Reason = ok ? null : reason, Error = error }).ConfigureAwait(false);
        if (_files.Length <= 2000) _job.Raise();          // the regular updates are enough for big folders
        Interlocked.Increment(ref _resolved);        // only AFTER the result was sent, so "done" can never overtake a fileresult
        await CompleteIfDoneAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------ resume state

    private async Task SaveStateLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try { while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) PersistAllState(); }
        catch (OperationCanceledException) { }
    }

    private void PersistAllState()
    {
        if (_discardState) return;
        foreach (var f in _files)
        {
            if (!f.Dirty) continue;
            lock (f.IoLock) PersistState(f);
        }
    }

    private void PersistState(RecvFile f)
    {
            bool[] copy; SafeFileHandle? h;
            lock (f.Lock)
            {
                if (!f.Dirty || f.Finalizing || f.AlreadyPresent || f.DoneCount == 0 || f.WriteError != null) return;
                copy = (bool[])f.Done.Clone();     // snapshot BEFORE the flush: everything in it is already written
                f.Dirty = false; h = f.Handle;
            }
            try
            {
                if (h != null && !h.IsClosed) RandomAccess.FlushToDisk(h);
                var st = new StateFile
                {
                    SenderId = _hello.DeviceId ?? "", Size = f.Entry.Size, MTimeTicks = f.Entry.MTimeTicks,
                    ChunkSize = _chunkSize, FinalPath = f.FinalPath, Done = Bits.Encode(copy),
                };
                string tmp = f.StatePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(st));
                File.Move(tmp, f.StatePath, overwrite: true);
            }
            catch { lock (f.Lock) f.Dirty = true; }
    }

    private void CloseHandles()
    {
        foreach (var f in _files) lock (f.IoLock) lock (f.Lock) { try { f.Handle?.Dispose(); } catch { } f.Handle = null; }
    }

    private void DeletePartials()
    {
        _discardState = true;
        CloseHandles();
        foreach (var f in _files)
        {
            if (f.AlreadyPresent || f.Finalizing && _job.Files[f.Entry.Id].Status == FileStatus.Verified) continue;
            try { File.Delete(f.PartPath); } catch { }
            try { File.Delete(f.StatePath); } catch { }
        }
    }
}
