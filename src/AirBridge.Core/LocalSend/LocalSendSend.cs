using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace AirBridge.Core.LocalSend;

/// <summary>One outgoing transfer to a phone or another device with the LocalSend app.</summary>
internal sealed class LocalSendSend
{
    private readonly LocalSendService _svc;
    private readonly PeerEndpoint _peer;
    private readonly IReadOnlyList<string> _paths;
    private readonly string? _text;
    private readonly TransferJob _job;
    private CancellationTokenSource _cts = new();
    private PauseGate _gate = new();
    private bool _userCancelled, _interrupted;
    private int _running;

    public LocalSendSend(LocalSendService svc, PeerEndpoint peer, IReadOnlyList<string> paths, string? text)
    {
        _svc = svc; _peer = peer; _paths = paths; _text = text;
        _job = new TransferJob
        {
            Direction = TransferDirection.Send, Kind = PeerKind.LocalSend, PeerName = peer.Name, PeerAddress = peer.Address.ToString(), PeerDeviceId = peer.DeviceId, PeerFingerprint = peer.Fingerprint,
        };
        _job.PauseHook = () => { _gate.Pause(); _job.SetStatus(TransferStatus.Paused); return Task.CompletedTask; };
        _job.ResumeHook = () =>
        {
            if (_job.Status == TransferStatus.Paused) { _gate.Resume(); _job.SetStatus(TransferStatus.Transferring); }
            else _ = Task.Run(RunAsync);                                    // failed or interrupted: from the beginning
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

    public TransferJob Start()
    {
        _svc.Transfer.Register(_job);
        _ = Task.Run(RunAsync);
        return _job;
    }

    private async Task RunAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        _cts = new CancellationTokenSource(); _gate = new PauseGate();
        _userCancelled = _interrupted = false;
        _job.ResetForRetry();
        var ct = _cts.Token;
        string? session = null;
        using var http = _svc.Client(_peer.Fingerprint);
        try
        {
            _job.SetStatus(TransferStatus.Preparing);
            _job.LinkText = LocalNet.LinkTowards(_peer.Address);
            if (_text == null)
            {
                var m = await Task.Run(() => Manifest.Build(_paths), ct).ConfigureAwait(false);
                if (m.Files.Count > Ls.MaxFiles) throw new InvalidOperationException("Too many files for a phone. Send them in several parts, or as a zip.");
                _job.SetManifest(m.Files, m.Total, m.Title);
            }
            else
            {
                int bytes = System.Text.Encoding.UTF8.GetByteCount(_text);
                _job.SetManifest(new() { new FileProgress { Path = "Text", Size = bytes } }, bytes, "Text");
            }
            _job.SetBytes(0);

            _job.SetStatus(TransferStatus.WaitingForAccept);
            var asked = System.Diagnostics.Stopwatch.StartNew();
            var accepted = await PrepareAsync(http, ct).ConfigureAwait(false);
            // Nobody can read a question and press a button this fast. People wonder why the other device did not ask.
            if (_text == null && asked.ElapsedMilliseconds < 600) _job.Note = $"{_peer.Name} accepted by itself, without a question. In LocalSend that is its \"Quick Save\" setting.";
            if (accepted == null)                                           // the text was shown, or the receiver already has everything
            {
                foreach (var f in _job.Files) { f.Status = FileStatus.Done; f.StartedUtc ??= DateTime.UtcNow; f.CompletedUtc = DateTime.UtcNow; }
                _job.SetBytes(_job.TotalBytes);
                _job.SetStatus(TransferStatus.Completed);
                return;
            }
            session = accepted.SessionId ?? throw new InvalidDataException("Unexpected answer from the other device.");
            var tokens = accepted.Files ?? new();
            if (tokens.Count < _job.FileCount)                              // the receiver may pick only some of the files
            {
                var wanted = _job.Files.Where(f => tokens.ContainsKey(Key(f))).ToList();
                _job.SetManifest(wanted, wanted.Sum(f => f.Size), wanted.Count == 1 ? wanted[0].Path : $"{wanted.Count:N0} files");
            }

            _job.SetStatus(TransferStatus.Transferring);
            await Parallel.ForEachAsync(_job.Files, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (f, c) => await UploadAsync(http, session, f, tokens[Key(f)], c).ConfigureAwait(false)).ConfigureAwait(false);
            _job.SetStatus(TransferStatus.Completed);
        }
        catch (Exception ex)
        {
            if (session != null || _job.Status == TransferStatus.WaitingForAccept)
                try
                {
                    using var t = new CancellationTokenSource(2000);
                    using var bye = _svc.Client(_peer.Fingerprint);
                    using var r = await bye.PostAsync(Url("cancel" + (session != null ? "?sessionId=" + Uri.EscapeDataString(session) : "")), null, t.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { }
            if (_userCancelled) _job.SetStatus(TransferStatus.Cancelled);
            else if (_interrupted) _job.SetStatus(TransferStatus.Interrupted, "Transfer Mode stopped - press Resume to send again.");
            else if (ex is Declined d) _job.SetStatus(TransferStatus.Declined, d.Message);
            else _job.SetStatus(TransferStatus.Failed, Explain(ex));
        }
        finally
        {
            _svc.Transfer.LogJob(_job);
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private sealed class Declined : Exception { public Declined(string m) : base(m) { } }

    private string Url(string path) => LocalSendService.Url(_peer.Address, _peer.Port, path);
    private static string Key(FileProgress f) => "f" + f.Id;

    private string Explain(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException) return $"{_peer.Name} did not prove the identity it announced. Nothing was sent.";
            if (e is System.Net.Sockets.SocketException && _job.TransferredBytes > 0) return $"{_peer.Name} stopped the transfer, or the connection was lost.";
            if (e is System.Net.Sockets.SocketException) return $"{_peer.Name} cannot be reached. Keep LocalSend open on it, with the screen on.";
        }
        return ex.Message;
    }

    private async Task<LsPrepareResponse?> PrepareAsync(HttpClient http, CancellationToken ct)
    {
        var request = new LsPrepareRequest { Info = _svc.SelfInfo(), Files = new() };
        foreach (var f in _job.Files)
            request.Files[Key(f)] = new LsFile
            {
                Id = Key(f), FileName = _text != null ? "text.txt" : f.Path, Size = f.Size, FileType = _text != null ? "text/plain" : Ls.MimeOf(f.Path), Preview = _text,
                Metadata = f.MTimeTicks > 0 ? new LsMetadata { Modified = new DateTime(f.MTimeTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) } : null,
            };

        string? pin = null;
        while (true)
        {
            using var r = await http.PostAsJsonAsync(Url("prepare-upload" + (pin != null ? "?pin=" + Uri.EscapeDataString(pin) : "")), request, Ls.Json, ct).ConfigureAwait(false);
            switch ((int)r.StatusCode)
            {
                case 200: return await r.Content.ReadFromJsonAsync<LsPrepareResponse>(Ls.Json, ct).ConfigureAwait(false) ?? throw new InvalidDataException("Unexpected answer from the other device.");
                case 204: return null;
                case 401:
                    pin = _svc.PinHandler is { } ask ? await ask(_peer.Name, pin != null).WaitAsync(ct).ConfigureAwait(false) : null;
                    if (string.IsNullOrEmpty(pin)) throw new Declined($"{_peer.Name} asks for a PIN.");
                    continue;
                case 403: throw new Declined($"{_peer.Name} declined.");
                case 409: throw new Declined($"{_peer.Name} is busy with another transfer.");
                case 429: throw new Declined("Too many wrong PINs. Try again later.");
                default: throw new InvalidDataException($"{_peer.Name} answered with an error ({(int)r.StatusCode}).");
            }
        }
    }

    private async Task UploadAsync(HttpClient http, string session, FileProgress f, string token, CancellationToken ct)
    {
        f.Status = FileStatus.Transferring; f.StartedUtc = DateTime.UtcNow; f.Error = null;
        _job.CurrentFile = f.Path;
        bool ok = false;
        try
        {
            using var body = _text != null ? new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(_text)) : (HttpContent)new FileBody(this, f, ct);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var r = await http.PostAsync(Url($"upload?sessionId={Uri.EscapeDataString(session)}&fileId={Key(f)}&token={Uri.EscapeDataString(token)}"), body, ct).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode)
                throw r.StatusCode == HttpStatusCode.Forbidden || r.StatusCode == HttpStatusCode.Conflict ? new Declined($"{_peer.Name} stopped the transfer.") : new InvalidDataException($"{_peer.Name} could not store {f.Path} (error {(int)r.StatusCode}).");
            ok = true;
        }
        catch (Exception ex) { f.Error = Explain(ex); throw; }
        finally
        {
            f.Status = ok ? FileStatus.Done : FileStatus.Failed;
            f.CompletedUtc = DateTime.UtcNow;
            _svc.Transfer.LogFile(_job, f, ok ? "OK" : "Warning");
        }
    }

    private sealed class FileBody : HttpContent
    {
        private readonly LocalSendSend _o; private readonly FileProgress _f; private readonly CancellationToken _ct;
        public FileBody(LocalSendSend o, FileProgress f, CancellationToken ct) { _o = o; _f = f; _ct = ct; }

        protected override bool TryComputeLength(out long length) { length = _f.Size; return true; }

        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context)
        {
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var file = new FileStream(_f.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long left = _f.Size;
                while (left > 0)
                {
                    await _o._gate.WaitAsync(_ct).ConfigureAwait(false);
                    int n = await file.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), _ct).ConfigureAwait(false);
                    if (n == 0) throw new InvalidDataException($"{_f.Path} became shorter while it was being sent.");
                    hash.AppendData(buf, 0, n);
                    await target.WriteAsync(buf.AsMemory(0, n), _ct).ConfigureAwait(false);
                    left -= n;
                    _o._job.AddBytes(n);
                }
                _f.Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
        }
    }
}
