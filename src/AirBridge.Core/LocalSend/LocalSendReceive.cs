using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace AirBridge.Core.LocalSend;

/// <summary>One incoming transfer from a phone: ask the person, then store the files that are uploaded one by one.</summary>
internal sealed class LocalSendReceive
{
    private sealed class Slot
    {
        public string Token = "", FinalPath = "";
        public string? Sha256;
        public DateTime? Modified;
        public required FileProgress Progress;
        public int Busy;
    }

    private readonly LocalSendService _svc;
    private readonly LsPrepareRequest _request;
    private readonly string _proven;                          // fingerprint of the client certificate, "" if none
    private readonly TransferJob _job;
    private readonly PauseGate _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private long _lastActivity = Environment.TickCount64;
    private int _uploading, _ended;

    public string SessionId { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public IPAddress Remote { get; }
    public bool IsWaiting => _job.Status is TransferStatus.Preparing or TransferStatus.WaitingForAccept;
    public bool IsOver => _job.IsFinished;

    public LocalSendReceive(LocalSendService svc, LsPrepareRequest request, IPAddress remote, string proven)
    {
        _svc = svc; _request = request; Remote = remote;
        // A certificate that does not belong to the claimed identity proves nothing about it.
        _proven = string.Equals(proven, request.Info?.Fingerprint, StringComparison.OrdinalIgnoreCase) ? proven : "";
        _job = new TransferJob
        {
            Direction = TransferDirection.Receive, Kind = PeerKind.LocalSend, PeerName = Ls.Clean(request.Info?.Alias, 48, remote.ToString()),
            PeerAddress = remote.ToString(), PeerFingerprint = _proven, PeerDeviceId = _proven.Length > 0 ? "ls:" + _proven : null,
        };
        _job.CancelHook = () => { End(TransferStatus.Cancelled, null); return Task.CompletedTask; };
        _job.PauseHook = () => { _gate.Pause(); _job.SetStatus(TransferStatus.Paused); return Task.CompletedTask; };
        _job.ResumeHook = () => { _gate.Resume(); Touch(); _job.SetStatus(TransferStatus.Transferring); return Task.CompletedTask; };
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);
    public void Stop(string why) => End(TransferStatus.Cancelled, why);
    public void CancelledBySender() => End(TransferStatus.Cancelled, "Cancelled by the sending device.");

    /// <summary>The first caller decides how the transfer ended.</summary>
    private bool End(TransferStatus status, string? error)
    {
        if (_job.IsFinished || Interlocked.Exchange(ref _ended, 1) == 1) return false;
        _job.SetStatus(status, error);
        _gate.Resume();
        if (status != TransferStatus.Completed) _cts.Cancel();         // uploads in progress stop and delete their partial file
        if (_job.FileCount > 0) _svc.Transfer.LogJob(_job);
        _svc.Forget(this);
        return true;
    }

    // ------------------------------------------------------------------------------------ prepare-upload

    public async Task<(int, object?)> AskAsync(HttpConnection http, CancellationToken ct)
    {
        try { return await AskCoreAsync(http, ct).ConfigureAwait(false); }
        catch { End(TransferStatus.Failed, "The request could not be handled."); throw; }
    }

    private async Task<(int, object?)> AskCoreAsync(HttpConnection http, CancellationToken ct)
    {
        var settings = _svc.Settings.Current;
        bool trusted = _proven.Length > 0 && _svc.Audit.IsTrusted(_proven);
        if (settings.ReceiveFrom == "Nobody" || settings.ReceiveFrom == "Trusted" && !trusted) { End(TransferStatus.Declined, "Receiving is limited in Settings."); throw new HttpProblem(403, "Rejected"); }

        var files = _request.Files;
        if (files == null || files.Count == 0 || files.Count > Ls.MaxFiles || files.Any(f => f.Value == null || f.Value.Size < 0 || f.Key.Length > 200)) throw new HttpProblem(400, "Invalid file list");

        // A message: one text "file" that carries its content in the request itself.
        var only = files.Count == 1 ? files.Values.First() : null;
        string? text = only?.Preview != null && only.FileType?.StartsWith("text", StringComparison.OrdinalIgnoreCase) == true ? only.Preview : null;
        if (text is { Length: > 1 << 20 }) throw new HttpProblem(413, "Message too long");

        string root = settings.DownloadFolder;
        long total = 0;
        if (text == null)
        {
            Directory.CreateDirectory(root);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<FileProgress>();
            foreach (var (id, f) in files)
            {
                string name = SafePath.Clean(f.FileName ?? "file");
                if (settings.SortReceived) name = ReceivedFolder.Sorted(name);
                string path = SafePath.Resolve(root, name) ?? throw new HttpProblem(400, "Invalid file name");
                path = SafePath.UniqueName(path);
                for (int i = 1; !used.Add(path); i++)                       // several "image.jpg" in one go are normal on phones
                    path = SafePath.UniqueName(Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}"));
                var p = new FileProgress { Id = list.Count, Path = Path.GetRelativePath(root, path).Replace('\\', '/'), Size = f.Size };
                list.Add(p);
                _slots[id] = new Slot
                {
                    Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), FinalPath = path, Progress = p,
                    Sha256 = f.Sha256 is { Length: 64 } ? f.Sha256 : null, Modified = ParseTime(f.Metadata?.Modified),
                };
                if ((total += f.Size) < 0) throw new HttpProblem(400, "Invalid file list");
            }
            _job.SetManifest(list, total, list.Count == 1 ? list[0].Path : $"{list.Count:N0} files");
            _job.LinkText = LinkInfo.FindByLocalAddress(_svc.LocalAddress) is { } nic ? LinkInfo.Describe(nic) : "";
            _svc.Transfer.Register(_job);
        }
        _job.SetStatus(TransferStatus.WaitingForAccept);

        try
        {
            if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace < total + 64L * 1024 * 1024)
            {
                End(TransferStatus.Declined, "Not enough free disk space.");
                throw new HttpProblem(403, "Not enough disk space");
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { /* network share: find out while writing */ }

        ApprovalResult decision = new(false);
        if (trusted && settings.AutoAcceptTrusted && text == null) decision = new(true);
        else if (_svc.Transfer.ApprovalHandler is { } ask)
        {
            var answer = ask(new IncomingTransferRequest
            {
                Job = _job, Kind = PeerKind.LocalSend, PeerName = _job.PeerName, PeerOs = Ls.Clean(_request.Info?.DeviceModel, 32, ""), PeerAddress = _job.PeerAddress,
                Fingerprint = _proven, PairingCode = "", CanRemember = _proven.Length > 0, PeerIsTrusted = trusted, FileCount = files.Count, TotalBytes = text != null ? only!.Size : total,
                SampleNames = _job.Files.Take(5).Select(f => f.Path).ToList(), Text = text,
            });
            // The phone may give up while the question is on screen.
            var over = Task.Delay(Timeout.Infinite, _cts.Token);
            var first = await Task.WhenAny(answer, http.WatchForHangUpAsync(), over, Task.Delay(TimeSpan.FromMinutes(2), ct)).ConfigureAwait(false);
            if (first == answer) decision = await answer.ConfigureAwait(false);
            else if (first != over) End(TransferStatus.Cancelled, "The sending device gave up.");
        }
        if (_job.IsFinished) throw new HttpProblem(403, "Cancelled");

        if (text != null)
        {
            _svc.Audit.Log(new AuditEntry { Category = AuditCategory.Transfer, Action = "TextReceived", Summary = $"Text from {_job.PeerName} ({text.Length:N0} characters).", PeerName = _job.PeerName, PeerIp = _job.PeerAddress });
            End(TransferStatus.Completed, null);
            return (204, null);                                             // "got it, nothing to upload"
        }
        _svc.Audit.Log(new AuditEntry
        {
            Category = AuditCategory.Security, Action = decision.Accepted ? "PhoneAccepted" : "PhoneDeclined", Status = decision.Accepted ? "OK" : "Warning",
            Summary = $"{(decision.Accepted ? "Accepted" : "Declined")} files from {_job.PeerName} ({_job.PeerAddress}){(trusted ? ", remembered device" : "")}{(decision.RememberDevice ? "; device remembered" : "")}.",
            PeerName = _job.PeerName, PeerIp = _job.PeerAddress, PeerDeviceId = _job.PeerDeviceId,
        });
        if (!decision.Accepted) { End(TransferStatus.Declined, "You declined."); throw new HttpProblem(403, "Rejected"); }
        if (decision.RememberDevice && _proven.Length > 0)
        {
            _svc.Audit.UpsertPeer(new PeerRecord { DeviceId = "ls:" + _proven, Hostname = _job.PeerName, Ip = _job.PeerAddress, Os = "LocalSend", Fingerprint = _proven });
            _svc.Audit.SetTrusted(_proven, true);
        }

        Touch();
        _job.SetStatus(TransferStatus.Transferring);
        _ = Task.Run(WatchIdleAsync);
        return (200, new LsPrepareResponse { SessionId = SessionId, Files = _slots.ToDictionary(s => s.Key, s => s.Value.Token) });
    }

    private static DateTime? ParseTime(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) && t.Year is > 1980 and < 2108 ? t : null;

    /// <summary>A phone that goes to sleep simply stops; do not wait for ever.</summary>
    private async Task WatchIdleAsync()
    {
        while (!_job.IsFinished)
        {
            await Task.Delay(2000).ConfigureAwait(false);
            if (_job.Status == TransferStatus.Paused || Volatile.Read(ref _uploading) > 0) { Touch(); continue; }
            if (Environment.TickCount64 - Interlocked.Read(ref _lastActivity) > 60_000)
                End(TransferStatus.Failed, $"The device stopped sending: {_job.FilesDone} of {_job.FileCount} files arrived.");
        }
    }

    // ------------------------------------------------------------------------------------ upload

    public async Task<int> UploadAsync(HttpConnection http, HttpRequestHead head, CancellationToken serverCt)
    {
        head.Query.TryGetValue("fileId", out var id);
        head.Query.TryGetValue("token", out var token);
        if (id == null || token == null || !_slots.TryGetValue(id, out var slot) ||
            !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(token), System.Text.Encoding.UTF8.GetBytes(slot.Token))) throw new HttpProblem(403, "Invalid token");
        if (IsWaiting || _job.IsFinished) throw new HttpProblem(403, "Not accepted");
        if (Interlocked.Exchange(ref slot.Busy, 1) == 1) throw new HttpProblem(409, "File is already being received");       // stays 1 once it is complete

        var p = slot.Progress;
        string part = slot.FinalPath + ".abpart";
        long written = 0;
        bool ok = false;
        Interlocked.Increment(ref _uploading);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(serverCt, _cts.Token);
        try
        {
            p.Status = FileStatus.Transferring; p.Error = null; p.StartedUtc = DateTime.UtcNow;
            _job.CurrentFile = p.Path;
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(part, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0, Options = FileOptions.Asynchronous, PreallocationSize = p.Size }))
            {
                await http.ReadBodyAsync(head, p.Size, async data =>
                {
                    await _gate.WaitAsync(both.Token).ConfigureAwait(false);
                    await file.WriteAsync(data, both.Token).ConfigureAwait(false);
                    hash.AppendData(data.Span);
                    written += data.Length;
                    _job.AddBytes(data.Length);
                }, both.Token).ConfigureAwait(false);
                if (written != p.Size) throw new HttpProblem(400, "Incomplete file");
            }
            p.Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (slot.Sha256 != null && !slot.Sha256.Equals(p.Sha256, StringComparison.OrdinalIgnoreCase)) throw new HttpProblem(422, "SHA-256 does not match");

            if (_svc.Settings.Current.MarkReceived) DownloadMark.Set(part);
            if (File.Exists(slot.FinalPath)) slot.FinalPath = FreeName(slot.FinalPath);
            File.Move(part, slot.FinalPath, overwrite: false);
            if (slot.Modified is { } time) try { File.SetLastWriteTimeUtc(slot.FinalPath, time); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            ok = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpProblem or TimeoutException)
        {
            p.Error = ex.Message;
            throw ex is HttpProblem ? ex : new HttpProblem(500, "The file could not be stored");
        }
        finally
        {
            p.CompletedUtc = DateTime.UtcNow;
            p.Status = ok ? slot.Sha256 != null ? FileStatus.Verified : FileStatus.Done : FileStatus.Failed;
            if (!ok)
            {
                _job.AddBytes(-written);
                try { File.Delete(part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                Volatile.Write(ref slot.Busy, 0);                           // the phone may try this file again
            }
            _svc.Transfer.LogFile(_job, p, ok ? "OK" : "Warning");
            Touch();
            Interlocked.Decrement(ref _uploading);
        }
        if (_job.FilesDone == _job.FileCount) End(TransferStatus.Completed, null); else _job.Raise();
        return 200;
    }

    private static string FreeName(string path)
    {
        for (int i = 1; ; i++)
        {
            string c = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
            if (!File.Exists(c) && !Directory.Exists(c)) return c;
        }
    }
}
