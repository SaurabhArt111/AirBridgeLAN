using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Core.QuickShare;

/// <summary>One outgoing transfer to an Android phone.</summary>
internal sealed class QuickShareSend
{
    private const int ChunkSize = 512 * 1024, SlowChunkSize = 32 * 1024;
    private readonly QuickShareService _svc;
    private readonly PeerEndpoint _peer;
    private readonly IReadOnlyList<string> _paths;
    private readonly string? _text;
    private readonly TransferJob _job;
    private CancellationTokenSource _cts = new();
    private PauseGate _gate = new();
    private bool _userCancelled, _interrupted;
    private int _running;

    public QuickShareSend(QuickShareService svc, PeerEndpoint peer, IReadOnlyList<string> paths, string? text)
    {
        _svc = svc; _peer = peer; _paths = paths; _text = text;
        _job = new TransferJob { Direction = TransferDirection.Send, Kind = PeerKind.QuickShare, PeerName = peer.Name, PeerAddress = peer.Mac != null ? "Bluetooth" : peer.Address.ToString(), PeerDeviceId = peer.DeviceId };
        _job.PauseHook = () => { _gate.Pause(); _job.SetStatus(TransferStatus.Paused); return Task.CompletedTask; };
        _job.ResumeHook = () =>
        {
            if (_job.Status == TransferStatus.Paused) { _gate.Resume(); _job.SetStatus(TransferStatus.Transferring); }
            else _ = Task.Run(RunAsync);
            return Task.CompletedTask;
        };
        _job.CancelHook = () =>
        {
            _userCancelled = true; _gate.Resume(); _cts.Cancel();
            if (_job.Status == TransferStatus.Interrupted) _job.SetStatus(TransferStatus.Cancelled);
            return Task.CompletedTask;
        };
        _job.InterruptHook = () => { _interrupted = true; _gate.Resume(); _cts.Cancel(); };
    }

    public TransferJob Start() { _svc.Transfer.Register(_job); _ = Task.Run(RunAsync); return _job; }

    private sealed class Declined : Exception { public Declined(string m) : base(m) { } }

    private async Task RunAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        _cts = new CancellationTokenSource(); _gate = new PauseGate(); _userCancelled = _interrupted = false;
        _job.ResetForRetry();
        var ct = _cts.Token;
        SecureChannel? channel = null; PayloadReader? reader = null;
        _joined = null;
        using var alive = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            _job.SetStatus(TransferStatus.Preparing);
            _job.LinkText = Bluetooth ? "Bluetooth" : LocalNet.LinkTowards(_peer.Address);
            byte[]? text = _text != null ? Encoding.UTF8.GetBytes(_text) : null;
            if (text != null) _job.SetManifest(new() { new FileProgress { Path = "Text", Size = text.Length } }, text.Length, "Text");
            else
            {
                var m = await Task.Run(() => Manifest.Build(_paths), ct).ConfigureAwait(false);
                if (m.Files.Count > 1000) throw new InvalidOperationException("Too many files for Quick Share. Send them in several parts, or as a zip.");
                _job.SetManifest(m.Files, m.Total, m.Title);
            }
            _job.SetBytes(0);

            // ---- connect
            _job.SetStatus(TransferStatus.Connecting);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(Bluetooth ? 25 : 15));
                channel = await ConnectAsync(limit.Token).ConfigureAwait(false);
                await channel.SendRawAsync(Frames.Request(_svc.EndpointId, _svc.Name, _svc.EndpointInfo, Bluetooth), limit.Token).ConfigureAwait(false);
                await channel.HandshakeAsClientAsync(limit.Token).ConfigureAwait(false);
                await channel.SendRawAsync(Frames.Connected(), limit.Token).ConfigureAwait(false);
                var response = PbMessage.Parse(await channel.ReceiveHandshakeAsync(limit.Token).ConfigureAwait(false)).Message(2);
                if (response?.Int(1) != Frames.ConnectionResponse || response.Message(3) is { } a && a.Int(3) == 2) throw new Declined($"{_peer.Name} refused the connection.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException($"{_peer.Name} does not answer. Keep its Quick Share screen open."); }

            reader = new PayloadReader(channel);
            if (Bluetooth) reader.Offered = u => { if (u.Int(1) == Upgrade.PathAvailable && u.Message(2) is { } path) _ = SpeedUpAsync(channel, path, ct); };
            _ = reader.KeepAliveAsync(alive.Token);
            _job.PairingCode = channel.Pin;
            await reader.SendAsync(Frames.PairedKey(), ct).ConfigureAwait(false);

            // ---- introduce: starts when the other side has answered the (empty) key check
            var ids = _job.Files.Select(_ => PayloadReader.NewId()).ToList();
            bool introduced = false, accepted = false;
            while (!accepted)
            {
                if (await reader.NextAsync(ct).ConfigureAwait(false) is not { } m) throw new Declined($"{_peer.Name} ended the connection.");
                var v1 = PbMessage.Parse(m.Data).Message(2);
                switch (v1?.Int(1))
                {
                    case Frames.PairedKeyEncryption: await reader.SendAsync(Frames.PairedResult(), ct).ConfigureAwait(false); break;
                    case Frames.PairedKeyResult when !introduced:
                        introduced = true;
                        await reader.SendAsync(Frames.Introduce(Introduction(ids, text)), ct).ConfigureAwait(false);
                        _job.SetStatus(TransferStatus.WaitingForAccept);
                        break;
                    case Frames.Response:
                        switch ((int)(v1.Message(3)?.Int(1) ?? 0))
                        {
                            case Frames.Accept: accepted = true; break;
                            case Frames.NoSpace: throw new Declined($"{_peer.Name} has not enough free space.");
                            case Frames.TimedOut: throw new Declined($"Nobody accepted on {_peer.Name}.");
                            case Frames.Unsupported: throw new Declined($"{_peer.Name} cannot receive this kind of file.");
                            default: throw new Declined($"{_peer.Name} declined.");
                        }
                        break;
                    case Frames.Cancel: throw new Declined($"{_peer.Name} cancelled.");
                }
            }

            // ---- data; listen meanwhile for "cancel"
            _job.SetStatus(TransferStatus.Transferring);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var listen = ListenAsync(reader, stop.Token);
            var send = text != null ? SendTextAsync(reader, ids[0], text, stop.Token) : SendFilesAsync(channel, ids, stop.Token);
            if (await Task.WhenAny(send, listen).ConfigureAwait(false) == listen && !send.IsCompleted)
            {
                stop.Cancel();
                try { await send.ConfigureAwait(false); } catch { }
                ct.ThrowIfCancellationRequested();
                await listen.ConfigureAwait(false);
                throw new Declined($"{_peer.Name} stopped the transfer.");
            }
            await send.ConfigureAwait(false);
            // Closing right away could throw away data that is still on its way: wait until the phone hangs up.
            await channel.SendAsync(Frames.Bye(), ct).ConfigureAwait(false);
            await Task.WhenAny(listen, Task.Delay(TimeSpan.FromSeconds(10), ct)).ConfigureAwait(false);
            stop.Cancel();
            foreach (var f in _job.Files) { f.Status = FileStatus.Done; _svc.Transfer.LogFile(_job, f, "OK"); }
            _job.SetStatus(TransferStatus.Completed);
        }
        catch (Exception ex)
        {
            if (_userCancelled || _interrupted)
                try { using var t = new CancellationTokenSource(1500); if (reader != null) await reader.SendAsync(Frames.Cancelled(), t.Token).ConfigureAwait(false); if (channel != null) await channel.SendAsync(Frames.Bye(), t.Token).ConfigureAwait(false); await Task.Delay(200, t.Token).ConfigureAwait(false); } catch { }
            if (_userCancelled) _job.SetStatus(TransferStatus.Cancelled);
            else if (_interrupted) _job.SetStatus(TransferStatus.Interrupted, "Transfer Mode stopped - press Resume to send again.");
            else if (ex is Declined) _job.SetStatus(TransferStatus.Declined, ex.Message);
            else if (ex is SocketException or EndOfStreamException) _job.SetStatus(TransferStatus.Failed, _job.TransferredBytes > 0 ? $"The connection to {_peer.Name} was lost." : $"{_peer.Name} cannot be reached. Keep its Quick Share screen open.");
            else _job.SetStatus(TransferStatus.Failed, ex.Message);
        }
        finally
        {
            alive.Cancel();
            channel?.Dispose();
            Interlocked.Exchange(ref _joined, null)?.Dispose();
            _svc.Transfer.LogJob(_job);
            Interlocked.Exchange(ref _running, 0);
        }
    }

    // ------------------------------------------------------------------------------------ without a common network

    private bool Bluetooth => _peer.Mac != null;
    private IDisposable? _joined;

    private async Task<SecureChannel> ConnectAsync(CancellationToken ct)
    {
        if (Bluetooth)
        {
            if (_svc.Radio is not { } radio) throw new IOException("Bluetooth is not available on this PC.");
            Stream s;
            try { s = await radio.ConnectAsync(_peer.Mac!, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw new IOException($"{_peer.Name} cannot be reached over Bluetooth. Keep its Quick Share screen open and hold it close to this PC."); }
            return new SecureChannel(s, s, slow: true);
        }
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        try { await tcp.ConnectAsync(_peer.Address, _peer.Port, ct).ConfigureAwait(false); return new SecureChannel(tcp); }
        catch { tcp.Dispose(); throw; }
    }

    /// <summary>The phone opened a Wi-Fi of its own for this transfer: go there. If that fails everything stays on Bluetooth.</summary>
    private async Task SpeedUpAsync(SecureChannel channel, PbMessage path, CancellationToken ct)
    {
        int medium = (int)path.Int(1);
        TcpClient? tcp = null; IDisposable? joined = null;
        try
        {
            if (medium != Upgrade.Hotspot || path.Message(2) is not { } wifi || !System.Net.IPAddress.TryParse(wifi.Text(4), out var address) || !IPv4Util.IsPrivate(address) || wifi.Int(3) is < 1 or > 65535)
                throw new IOException("It offered a way this PC does not know.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(40));
            joined = await _svc.Radio!.JoinAsync(wifi.Text(1), wifi.Text(2), limit.Token).ConfigureAwait(false);
            tcp = await DialAsync(address, (int)wifi.Int(3), limit.Token).ConfigureAwait(false);
            var fresh = new SecureChannel(tcp);
            await fresh.SendRawAsync(Upgrade.Introduce(_svc.EndpointId), limit.Token).ConfigureAwait(false);
            if (path.Int(9) == 1 && Upgrade.Of(PbMessage.Parse(await fresh.ReceiveHandshakeAsync(limit.Token).ConfigureAwait(false)))?.Int(1) != Upgrade.IntroductionAck) throw new IOException("Unexpected answer.");
            channel.Switched += () => { _job.LinkText = "Direct Wi-Fi"; _job.Raise(); };
            _joined = joined; joined = null;
            var (s, owner) = fresh.Release(); tcp = null;
            await channel.SwitchToAsync(s, owner, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            tcp?.Dispose(); joined?.Dispose();
            if (ct.IsCancellationRequested) return;
            _svc.Transfer.Audit.Log(new AuditEntry { Category = AuditCategory.Transfer, Action = "StaysOnBluetooth", Status = "Warning", PeerName = _peer.Name, Summary = $"The transfer to {_peer.Name} stays on Bluetooth: {ex.Message}" });
            try { await channel.SendAsync(Upgrade.Failed(medium), ct).ConfigureAwait(false); } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
    }

    /// <summary>Right after joining a Wi-Fi the address of this PC may still be missing.</summary>
    private static async Task<TcpClient> DialAsync(System.Net.IPAddress address, int port, CancellationToken ct)
    {
        while (true)
        {
            var tcp = new TcpClient(AddressFamily.InterNetwork);
            try { await tcp.ConnectAsync(address, port, ct).ConfigureAwait(false); return tcp; }
            catch (SocketException) when (!ct.IsCancellationRequested) { tcp.Dispose(); await Task.Delay(500, ct).ConfigureAwait(false); }
            catch { tcp.Dispose(); throw; }
        }
    }

    private PbWriter Introduction(List<long> ids, byte[]? text)
    {
        var w = new PbWriter();
        if (text != null)
            return w.Message(2, new PbWriter().Text(2, _text!.Length > 60 ? _text[..60] + "…" : _text).Int(3, Uri.TryCreate(_text.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? 2 /* URL */ : 1 /* TEXT */).Int(4, ids[0]).Int(5, text.Length).Int(6, ids[0]));
        for (int i = 0; i < _job.Files.Count; i++)
        {
            var f = _job.Files[i];
            string mime = LocalSend.Ls.MimeOf(f.Path), name = Path.GetFileName(f.Path), folder = f.Path.Contains('/') ? f.Path[..f.Path.LastIndexOf('/')] : "";
            int type = mime.Split('/')[0] switch { "image" => 1, "video" => 2, "audio" => 4, _ when mime == "application/vnd.android.package-archive" => 3, _ when mime is "application/pdf" or "text/plain" => 5, _ => 0 };
            var m = new PbWriter().Text(1, name).Int(2, type).Int(3, ids[i]).Int(4, f.Size).Text(5, mime).Int(6, ids[i]);
            if (folder.Length > 0) m.Text(7, folder);
            w.Message(1, m);
        }
        return w;
    }

    private async Task ListenAsync(PayloadReader reader, CancellationToken ct)
    {
        while (await reader.NextAsync(ct).ConfigureAwait(false) is { } m)
            if (PbMessage.Parse(m.Data).Message(2)?.Int(1) == Frames.Cancel) return;
    }

    private async Task SendTextAsync(PayloadReader reader, long id, byte[] text, CancellationToken ct)
    {
        _job.Files[0].StartedUtc = DateTime.UtcNow;
        await reader.SendAsync(text, ct, id).ConfigureAwait(false);
        _job.AddBytes(text.Length);
        _job.Files[0].CompletedUtc = DateTime.UtcNow;
    }

    private async Task SendFilesAsync(SecureChannel channel, List<long> ids, CancellationToken ct)
    {
        var buf = new byte[ChunkSize];
        for (int i = 0; i < _job.Files.Count; i++)
        {
            var f = _job.Files[i];
            f.Status = FileStatus.Transferring; f.StartedUtc = DateTime.UtcNow; _job.CurrentFile = f.Path;
            string name = Path.GetFileName(f.Path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var file = new FileStream(f.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            for (long at = 0; at < f.Size;)
            {
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                int n = await file.ReadAsync(buf.AsMemory(0, (int)Math.Min(channel.IsSlow ? SlowChunkSize : buf.Length, f.Size - at)), ct).ConfigureAwait(false);
                if (n == 0) throw new InvalidDataException($"{f.Path} became shorter while it was being sent.");
                hash.AppendData(buf, 0, n);
                await channel.SendAsync(Frames.Payload(ids[i], Frames.FilePayload, f.Size, at, buf.AsSpan(0, n), last: false, name), ct).ConfigureAwait(false);
                at += n;
                _job.AddBytes(n);
            }
            await channel.SendAsync(Frames.Payload(ids[i], Frames.FilePayload, f.Size, f.Size, default, last: true, name), ct).ConfigureAwait(false);
            f.Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(); f.CompletedUtc = DateTime.UtcNow;
        }
    }
}
