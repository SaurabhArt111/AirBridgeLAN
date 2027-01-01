using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Core.QuickShare;

/// <summary>One incoming connection from an Android phone.</summary>
internal sealed class QuickShareReceive
{
    private sealed class Slot
    {
        public required FileProgress Progress; public required string FinalPath;
        public FileStream? File; public IncrementalHash? Hash; public long Written;
        public string Part => FinalPath + ".abpart";
    }

    private readonly QuickShareService _svc;
    private readonly SecureChannel _channel;
    private readonly IPAddress? _remote;                     // null: over Bluetooth
    private string _endpointId = "";
    private List<long> _mediums = new();
    private IPAddress? _phoneAddress;                         // in the phone's own network, if it says so
    private DirectLink? _link;
    private readonly CancellationTokenSource _cts = new();
    private readonly PauseGate _gate = new();
    private readonly Dictionary<long, Slot> _files = new();
    private TransferJob? _job;
    private bool _accepted;
    private readonly TaskCompletionSource<bool> _decided = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _stopReason;

    public QuickShareReceive(QuickShareService svc, SecureChannel channel, IPAddress? remote) { _svc = svc; _channel = channel; _remote = remote; }

    public void Stop(string why) { _stopReason = why; _gate.Resume(); _decided.TrySetResult(false); _cts.Cancel(); }

    public async Task RunAsync(CancellationToken server)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(server, _cts.Token);
        try { await RunCoreAsync(both.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (_job is { IsFinished: false } j)
            {
                if (_cts.IsCancellationRequested || server.IsCancellationRequested)
                {
                    // Tell the phone; it would show "sending" otherwise.
                    try { using var t = new CancellationTokenSource(1500); var p = new PayloadReader(_channel); await p.SendAsync(Frames.Cancelled(), t.Token).ConfigureAwait(false); await _channel.SendAsync(Frames.Bye(), t.Token).ConfigureAwait(false); } catch { }
                    j.SetStatus(TransferStatus.Cancelled, _stopReason);
                }
                else if (!_accepted)
                {
                    j.SetStatus(TransferStatus.Cancelled, ex is GaveUpException ? "Cancelled on the phone, or it waited too long." : "The phone ended the connection before it was accepted.");
                    // The exact cause goes to the log: this is what a report about a phone that does not work needs.
                    _svc.Transfer.Audit.Log(new AuditEntry { Category = AuditCategory.Transfer, Action = "QuickShareEnded", Status = "Warning", PeerName = j.PeerName, PeerIp = j.PeerAddress,
                        Summary = $"Quick Share with {j.PeerName} ended before accepting: {ex.GetType().Name}: {ex.Message}" });
                }
                else j.SetStatus(TransferStatus.Failed, ex is EndOfStreamException ? $"The connection was lost: {j.FilesDone} of {j.FileCount} files arrived." : ex.Message);
                if (j.FileCount > 0) _svc.Transfer.LogJob(j);
            }
        }
        finally
        {
            foreach (var s in _files.Values)
            {
                s.Hash?.Dispose();
                if (s.File == null) continue;
                s.File.Dispose();
                try { File.Delete(s.Part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            _channel.Dispose();
            _link?.Dispose();
        }
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        // ---- handshake: a stranger gets 15 seconds
        string name = _remote?.ToString() ?? "A phone", type = "";
        var reader = new PayloadReader(_channel);
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            var t = limit.Token;
            var hello = PbMessage.Parse(await _channel.ReceiveHandshakeAsync(t).ConfigureAwait(false));
            if (Upgrade.Of(hello) is { } u) { await JoinOtherAsync(u, t).ConfigureAwait(false); return; }
            var request = hello.Message(2);
            if (request?.Int(1) != Frames.ConnectionRequest) return;
            if (request.Message(2) is { } r)
            {
                var (n, k) = Frames.ReadEndpointInfo(r.Bytes(6)); name = n ?? name; type = k;
                _endpointId = r.Text(1); _mediums = r.Ints(5);
                if (r.Message(7)?.Bytes(3) is { Length: 4 } own) _phoneAddress = new IPAddress(own);
            }
            await _channel.HandshakeAsServerAsync(await _channel.ReceiveHandshakeAsync(t).ConfigureAwait(false), t).ConfigureAwait(false);
            var response = PbMessage.Parse(await _channel.ReceiveHandshakeAsync(t).ConfigureAwait(false)).Message(2);
            if (response?.Int(1) != Frames.ConnectionResponse || response.Message(3) is not { } answer || answer.Int(3) != 1 && answer.Int(1) != 0) return;
            await _channel.SendRawAsync(Frames.Connected(), t).ConfigureAwait(false);
            await reader.SendAsync(Frames.PairedKey(), t).ConfigureAwait(false);
        }
        using var aliveStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = reader.KeepAliveAsync(aliveStop.Token);
        try
        {
            PbMessage? intro = null;
            while (intro == null)
            {
                if (await reader.NextAsync(ct).ConfigureAwait(false) is not { } m) return;
                PbMessage? v1;
                try { v1 = PbMessage.Parse(m.Data).Message(2); } catch (InvalidDataException) { continue; }
                if (v1?.Int(1) == Frames.PairedKeyEncryption) await reader.SendAsync(Frames.PairedResult(), ct).ConfigureAwait(false);
                else if (v1?.Int(1) == Frames.Introduction) intro = v1.Message(2);
            }
            await HandleAsync(reader, intro, name, type, ct).ConfigureAwait(false);
        }
        finally { aliveStop.Cancel(); }
    }

    /// <summary>This is the second, faster connection of a transfer that runs over Bluetooth.</summary>
    private async Task JoinOtherAsync(PbMessage introduction, CancellationToken ct)
    {
        if (introduction.Int(1) != Upgrade.Introduction || introduction.Message(3) is not { } who || _remote == null) return;
        if (new[] { who.Text(1), who.Text(3) }.FirstOrDefault(_svc.IsExpected) is not { } id) return;
        await _channel.SendRawAsync(Upgrade.Acknowledge(), ct).ConfigureAwait(false);
        var connection = _channel.Release();
        if (!_svc.Arrived(id, connection, _remote)) connection.Owner.Dispose();
    }

    /// <summary>
    /// Bluetooth is only good for finding each other. Offer the phone the network both are in, or a Wi-Fi of our own; files already arrive over
    /// Bluetooth meanwhile, and stay there if nothing faster works.
    /// </summary>
    private async Task SpeedUpAsync(PayloadReader reader, CancellationToken ct)
    {
        var job = _job!;
        try
        {
            bool sameNetwork = _phoneAddress != null && LocalNet.Addresses().Any(a => a.Contains(_phoneAddress));
            var ways = new List<int>();
            if (sameNetwork && _mediums.Contains(Upgrade.Lan)) ways.Add(Upgrade.Lan);
            if (_mediums.Contains(Upgrade.Hotspot)) ways.Add(Upgrade.Hotspot);
            foreach (int way in ways)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(way == Upgrade.Lan ? 8 : 40));
                reader.Offered = u => { if (u.Int(1) == Upgrade.Failure) try { limit.Cancel(); } catch (ObjectDisposedException) { } };
                try
                {
                    var arrival = _svc.ExpectAsync(_endpointId, limit.Token);
                    if (way == Upgrade.Lan) await _channel.SendAsync(Upgrade.Offer(LocalNet.Addresses().First(a => a.Contains(_phoneAddress!)).Address, _svc.Port), ct).ConfigureAwait(false);
                    else
                    {
                        _link ??= await _svc.Radio!.OpenLinkAsync(limit.Token).ConfigureAwait(false);
                        await _channel.SendAsync(Upgrade.Offer(_link, _svc.Port), ct).ConfigureAwait(false);
                    }
                    var (stream, owner, from) = await arrival.ConfigureAwait(false);
                    _channel.Switched += () => { job.LinkText = way == Upgrade.Lan ? LocalNet.LinkTowards(from) : "Direct Wi-Fi"; job.Raise(); };
                    await _channel.SwitchToAsync(stream, owner, ct).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                finally { reader.Offered = null; }
            }
            Say("the phone did not come over to Wi-Fi");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { if (!ct.IsCancellationRequested) Say(ex.Message); }
        catch (OperationCanceledException) { }

        void Say(string why) => _svc.Transfer.Audit.Log(new AuditEntry { Category = AuditCategory.Transfer, Action = "StaysOnBluetooth", Status = "Warning", PeerName = job.PeerName, Summary = $"The transfer from {job.PeerName} stays on Bluetooth: {why}." });
    }

    private async Task HandleAsync(PayloadReader reader, PbMessage intro, string name, string type, CancellationToken ct)
    {
        var settings = _svc.Settings.Current;
        async Task RefuseAsync(int status) { await reader.SendAsync(Frames.Answer(status), ct).ConfigureAwait(false); await Task.Delay(300, ct).ConfigureAwait(false); await _channel.SendAsync(Frames.Bye(), ct).ConfigureAwait(false); }

        // Quick Share proves no identity, so nobody can be a "remembered device" here.
        if (settings.ReceiveFrom != "Everyone") { await RefuseAsync(Frames.Reject).ConfigureAwait(false); return; }

        var files = intro.Messages(1).ToList();
        var texts = intro.Messages(2).ToDictionary(t => t.Int(4), t => t.Text(2));
        if (files.Count + texts.Count == 0) { await RefuseAsync(Frames.Unsupported).ConfigureAwait(false); return; }     // Wi-Fi passwords and the like

        string root = settings.DownloadFolder;
        long total = 0;
        var job = _job = new TransferJob { Direction = TransferDirection.Receive, Kind = PeerKind.QuickShare, PeerName = name, PeerAddress = _remote?.ToString() ?? "Bluetooth", PairingCode = _channel.Pin };
        if (files.Count > 0)
        {
            if (files.Count > 10_000) { await RefuseAsync(Frames.Reject).ConfigureAwait(false); return; }
            Directory.CreateDirectory(root);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<FileProgress>();
            foreach (var f in files)
            {
                long size = f.Int(4), id = f.Int(3);
                string folder = f.Text(7).Trim('/', '\\'), file = f.Text(1);
                if (size < 0 || (total += size) < 0 || _files.ContainsKey(id) || IncomingFiles.Allocate(root, folder.Length > 0 ? folder + "/" + file : file, settings.SortReceived, used) is not { } path)
                { await RefuseAsync(Frames.Reject).ConfigureAwait(false); return; }
                var p = new FileProgress { Id = list.Count, Path = Path.GetRelativePath(root, path).Replace('\\', '/'), Size = size };
                list.Add(p); _files[id] = new Slot { Progress = p, FinalPath = path };
            }
            job.SetManifest(list, total, list.Count == 1 ? list[0].Path : $"{list.Count:N0} files");
            job.LinkText = _remote != null ? LocalNet.LinkTowards(_remote) : "Bluetooth";
            job.CancelHook = () => { Stop("Cancelled on this PC."); return Task.CompletedTask; };
            _svc.Transfer.Register(job);
            if (!IncomingFiles.HasRoom(root, total))
            {
                await RefuseAsync(Frames.NoSpace).ConfigureAwait(false);
                job.SetStatus(TransferStatus.Declined, "Not enough free disk space."); _svc.Transfer.LogJob(job); return;
            }
        }
        job.SetStatus(TransferStatus.WaitingForAccept);

        // ---- ask, while still listening: the phone may cancel
        var ask = _svc.Transfer.ApprovalHandler?.Invoke(new IncomingTransferRequest
        {
            Job = job, Kind = PeerKind.QuickShare, PeerName = name, PeerOs = type, PeerAddress = job.PeerAddress, Fingerprint = "", PairingCode = _channel.Pin, CanRemember = false,
            FileCount = files.Count + texts.Count, TotalBytes = total, SampleNames = job.Files.Take(5).Select(f => f.Path).Concat(texts.Values.Where(t => t.Length > 0).Take(3)).ToList(), Items = IncomingItem.Summarize(files.Select(f => (SafePath.Clean((f.Text(7).Length > 0 ? f.Text(7) + "/" : "") + f.Text(1)), f.Int(4)))),
        }) ?? Task.FromResult(new ApprovalResult(false));
        reader.FileData = (id, offset, data, last) => StoreAsync(id, offset, data, last, ct);
        var next = reader.NextAsync(ct);
        var tooLong = Task.Delay(TimeSpan.FromMinutes(2), ct);
        var early = new Queue<(long Id, byte[] Data)>();
        Task first;
        while ((first = await Task.WhenAny(ask, next, tooLong).ConfigureAwait(false)) == next)
        {
            // Phones send more than the introduction while they wait: certificates, progress, texts. Only "cancel" and goodbye end it.
            if (await next.ConfigureAwait(false) is not { } m) throw new GaveUpException();
            if (texts.ContainsKey(m.Id)) early.Enqueue(m);
            else if (TypeOf(m.Data) == Frames.Cancel) throw new GaveUpException();
            next = reader.NextAsync(ct);
        }
        bool yes = first == ask && (await ask.ConfigureAwait(false)).Accepted;
        ct.ThrowIfCancellationRequested();
        _svc.Transfer.Audit.Log(new AuditEntry
        {
            Category = AuditCategory.Security, Action = yes ? "PhoneAccepted" : "PhoneDeclined", Status = yes ? "OK" : "Warning",
            Summary = $"{(yes ? "Accepted" : "Declined")} Quick Share from {name} ({job.PeerAddress}); code {_channel.Pin}.", PeerName = name, PeerIp = job.PeerAddress,
        });
        if (!yes)
        {
            _decided.TrySetResult(false);
            job.SetStatus(TransferStatus.Declined, "You declined.");
            if (job.FileCount > 0) _svc.Transfer.LogJob(job);
            await RefuseAsync(first == ask ? Frames.Reject : Frames.TimedOut).ConfigureAwait(false);
            return;
        }
        _accepted = true;
        job.PauseHook = () => { _gate.Pause(); job.SetStatus(TransferStatus.Paused); return Task.CompletedTask; };
        job.ResumeHook = () => { _gate.Resume(); job.SetStatus(TransferStatus.Transferring); return Task.CompletedTask; };
        job.SetStatus(TransferStatus.Transferring);
        await reader.SendAsync(Frames.Answer(Frames.Accept), ct).ConfigureAwait(false);
        _decided.TrySetResult(true);
        if (_remote == null && total > Upgrade.WorthIt && _svc.Radio != null) _ = SpeedUpAsync(reader, ct);

        // ---- data. File chunks arrive through StoreAsync while we wait for texts.
        int textsLeft = texts.Count;
        while (textsLeft > 0 || job.FilesDone < job.FileCount)
        {
            if (job.FilesDone < job.FileCount || textsLeft > 0)
            {
                (long Id, byte[] Data)? m;
                using var done = CancellationTokenSource.CreateLinkedTokenSource(ct, _allFiles.Token);
                if (early.TryDequeue(out var waiting)) m = waiting;
                else
                {
                    try { m = await next.WaitAsync(textsLeft > 0 ? ct : done.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }                 // every file is here
                    if (m == null) break;
                    next = reader.NextAsync(ct);
                }
                if (texts.ContainsKey(m.Value.Id))
                {
                    textsLeft--;
                    string text = Encoding.UTF8.GetString(m.Value.Data);
                    _svc.Transfer.Audit.Log(new AuditEntry { Category = AuditCategory.Transfer, Action = "TextReceived", Summary = $"Text from {name} ({text.Length:N0} characters).", PeerName = name, PeerIp = job.PeerAddress });
                    _svc.Transfer.RaiseText(name, text);
                }
                else if (TypeOf(m.Value.Data) == Frames.Cancel) { _stopReason = "Cancelled by the sending device."; _cts.Cancel(); ct.ThrowIfCancellationRequested(); }
            }
        }
        if (job.FilesDone < job.FileCount || textsLeft > 0) throw new EndOfStreamException();
        job.SetStatus(TransferStatus.Completed);
        if (job.FileCount > 0) _svc.Transfer.LogJob(job);
        // The phone closes the connection when it has shown "sent"; give it a moment, then say goodbye ourselves.
        try { await _channel.SendAsync(Frames.Bye(), ct).ConfigureAwait(false); await next.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or TimeoutException or SocketException or ObjectDisposedException or OperationCanceledException or CryptographicException) { }
    }

    private sealed class GaveUpException : IOException { public GaveUpException() : base("The sending device gave up.") { } }

    /// <summary>Type of a sharing message; 0 for anything that is not one.</summary>
    private static long TypeOf(byte[] data) { try { return PbMessage.Parse(data).Message(2)?.Int(1) ?? 0; } catch (InvalidDataException) { return 0; } }

    private readonly CancellationTokenSource _allFiles = new();

    private async Task StoreAsync(long id, long offset, ReadOnlyMemory<byte> data, bool last, CancellationToken ct)
    {
        // Some phones start with small files before the answer. Wait with reading on; nothing is written before the person agreed.
        if (!await _decided.Task.WaitAsync(ct).ConfigureAwait(false)) return;
        if (!_files.TryGetValue(id, out var s)) throw new InvalidDataException("The other device sent something it had not announced.");
        var p = s.Progress;
        if (p.Status == FileStatus.Done) { if (data.Length == 0) return; throw new InvalidDataException("Data after the end of a file."); }
        if (offset != s.Written || s.Written + data.Length > p.Size) throw new InvalidDataException($"{p.Path} does not match what was announced.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        if (s.File == null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(s.Part)!);
            s.File = new FileStream(s.Part, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0, Options = FileOptions.Asynchronous, PreallocationSize = p.Size });
            s.Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            p.Status = FileStatus.Transferring; p.StartedUtc = DateTime.UtcNow; _job!.CurrentFile = p.Path;
        }
        await s.File.WriteAsync(data, ct).ConfigureAwait(false);
        s.Hash!.AppendData(data.Span);
        s.Written += data.Length;
        _job!.AddBytes(data.Length);
        if (!last) return;
        if (s.Written != p.Size) throw new InvalidDataException($"{p.Path} is incomplete.");
        await s.File.DisposeAsync().ConfigureAwait(false);
        s.File = null;
        p.Sha256 = Convert.ToHexString(s.Hash.GetHashAndReset()).ToLowerInvariant();
        IncomingFiles.Finish(s.Part, s.FinalPath, _svc.Settings.Current.MarkReceived, null);
        p.Status = FileStatus.Done; p.CompletedUtc = DateTime.UtcNow;
        _svc.Transfer.LogFile(_job, p, "OK");
        if (_job.FilesDone == _job.FileCount) _allFiles.Cancel();
    }
}
