namespace AirBridge.Core.Transfer;

public enum TransferDirection { Send, Receive }

public enum TransferStatus
{
    Preparing, Connecting, WaitingForAccept, Transferring, Paused, Completed, Failed, Cancelled, Declined, Interrupted
}

/// <summary><c>Done</c>: complete, but the other side offers no checksum to compare (phones).
/// <c>Skipped</c>: could not be read (or stored under its name) and was left out; the rest of the transfer goes on.</summary>
public enum FileStatus { Pending, Transferring, Verifying, Verified, Done, HashMismatch, Failed, Skipped }

public sealed class FileProgress
{
    public int Id { get; init; }
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public FileStatus Status { get; set; } = FileStatus.Pending;
    public string? Sha256 { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    /// <summary>True when nothing had to be sent because the receiver already held every chunk.</summary>
    public bool FullyResumed { get; set; }
    /// <summary>Why the file is not verified (wrong hash, or the exact I/O error on the receiving PC).</summary>
    public string? Error { get; set; }
    internal string? FullPath { get; set; }          // sender side only
    internal long MTimeTicks { get; set; }
}

/// <summary>Observable state of one send or receive operation. Raises <see cref="Updated"/> ~4×/s while active.</summary>
public sealed class TransferJob
{
    private long _bytes;
    private readonly object _lock = new();
    private readonly double[] _history = new double[120];
    private int _historyCount;
    private Timer? _sampler;
    private long _lastSampleBytes;
    private DateTime _lastSampleUtc;
    private double _speed;

    public Guid Id { get; } = Guid.NewGuid();
    public TransferDirection Direction { get; init; }
    public PeerKind Kind { get; init; }
    public string PeerName { get; set; } = "";
    public string PeerAddress { get; set; } = "";
    public string? PeerMac { get; set; }
    public string? PeerDeviceId { get; set; }
    public string? PeerFingerprint { get; set; }

    public string Title { get; private set; } = "Preparing…";
    public TransferStatus Status { get; private set; } = TransferStatus.Preparing;
    public string? Error { get; private set; }
    /// <summary>Something worth knowing about a completed transfer, e.g. files that were left out.</summary>
    public string? Note { get; internal set; }
    /// <summary>Files found so far while a folder is being read.</summary>
    public int Scanned { get; internal set; }
    /// <summary>Six-digit code both PCs show; the receiver's person confirms they match.</summary>
    public string? PairingCode { get; set; }
    /// <summary>The other PC runs AirBridge 1.4 or older, whose code somebody in the middle could imitate with some effort.</summary>
    public bool HasOldCode { get; internal set; }
    /// <summary>Received without a question, because the person chose "Always accept" for this device earlier.</summary>
    public bool AcceptedAlways { get; internal set; }

    public long TotalBytes { get; private set; }
    public long TransferredBytes => Interlocked.Read(ref _bytes);
    public int FileCount { get; private set; }
    public int FilesDone => _trimmed?.Finished ?? Files.Count(f => f.Status is FileStatus.Verified or FileStatus.Done);
    public int FilesVerified => _trimmed?.Verified ?? Files.Count(f => f.Status == FileStatus.Verified);
    public List<FileProgress> Files { get; private set; } = new();
    public string CurrentFile { get; set; } = "";

    public DateTime StartedUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? EndedUtc { get; private set; }
    /// <summary>When data really started to flow (after the other person clicked Accept).</summary>
    public DateTime? TransferStartedUtc { get; private set; }
    private DateTime? _pausedAtUtc;
    private TimeSpan _pausedTotal;
    /// <summary>Connection the data uses, e.g. "1 Gbps Ethernet".</summary>
    public string LinkText { get; internal set; } = "";
    public double SpeedBytesPerSec => _speed;
    public long ResumedBytes { get; internal set; }

    public event Action<TransferJob>? Updated;

    internal Func<Task>? PauseHook, ResumeHook, CancelHook;
    internal Action? InterruptHook;

    public bool IsFinished => Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled or TransferStatus.Declined;
    public bool IsActive => !IsFinished && Status != TransferStatus.Interrupted;
    public bool CanPause => Status == TransferStatus.Transferring;
    public bool CanResume => Status is TransferStatus.Paused or TransferStatus.Interrupted
                             || (Status == TransferStatus.Failed && Direction == TransferDirection.Send);   // = "try again"
    public bool CanCancel => !IsFinished;

    /// <summary>Time spent moving data: excludes waiting for "Accept" and time spent paused.</summary>
    public TimeSpan Elapsed
    {
        get
        {
            var end = EndedUtc ?? DateTime.UtcNow;
            var paused = _pausedTotal + (_pausedAtUtc is { } p && end > p ? end - p : TimeSpan.Zero);
            var t = end - (TransferStartedUtc ?? StartedUtc) - paused;
            return t > TimeSpan.Zero ? t : TimeSpan.Zero;
        }
    }

    public readonly record struct FileCounts(int Verified, int Finished, int Mismatch, int Failed, int Verifying, int Skipped);
    private FileCounts? _trimmed;
    private FileCounts _counts;
    private long _countedAt;

    /// <summary>All counts in one pass. With very many files at most once a second.</summary>
    public FileCounts Count()
    {
        if (_trimmed is { } t) return t;
        var files = Files;
        if (files.Count > 5000 && IsActive && Environment.TickCount64 - Interlocked.Read(ref _countedAt) < 1000) return _counts;
        int verified = 0, done = 0, mismatch = 0, failed = 0, verifying = 0, skipped = 0;
        foreach (var f in files)
            switch (f.Status)
            {
                case FileStatus.Verified: verified++; break;
                case FileStatus.Done: done++; break;
                case FileStatus.HashMismatch: mismatch++; break;
                case FileStatus.Failed: failed++; break;
                case FileStatus.Verifying: verifying++; break;
                case FileStatus.Skipped: skipped++; break;
            }
        _counts = new(verified, verified + done, mismatch, failed, verifying, skipped);
        Interlocked.Exchange(ref _countedAt, Environment.TickCount64);
        return _counts;
    }

    /// <summary>A completed transfer of a huge folder keeps only what somebody may still look at, not hundreds of megabytes of names.</summary>
    internal void Trim()
    {
        if (Status != TransferStatus.Completed || Files.Count <= 5000) return;
        _trimmed = Count();
        Files = Files.Where(f => f.Status != FileStatus.Verified).Take(1000).Prepend(Files[0]).Distinct().ToList();
        Raise();
    }

    /// <summary>Everything arrived, apart from files that could not be read and were left out on purpose.</summary>
    internal bool IsComplete => Files.All(f => f.Status is FileStatus.Verified or FileStatus.Skipped) && Files.Any(f => f.Status == FileStatus.Verified);

    internal void NoteSkipped()
    {
        var left = Files.Where(f => f.Status == FileStatus.Skipped).ToList();
        Note = left.Count == 0 ? null : $"{left.Count:N0} file{(left.Count == 1 ? " was" : "s were")} left out: " +
            string.Join(", ", left.Take(3).Select(f => Path.GetFileName(f.Path) + (f.Error != null ? $" ({f.Error})" : ""))) + (left.Count > 3 ? ", …" : "") + ". The activity log lists them all.";
    }

    internal string FailureText()
    {
        var bad = Files.Where(f => f.Status is not (FileStatus.Verified or FileStatus.Done or FileStatus.Skipped)).ToList();
        if (bad.Count == 0) { NoteSkipped(); return "Nothing was sent. " + Note; }
        string names = string.Join(", ", bad.Take(3).Select(f => f.Path + (f.Error != null ? $" ({f.Error})" : "")));
        return $"{bad.Count:N0} file(s) could not be verified: {names}{(bad.Count > 3 ? ", …" : "")}";
    }
    public TimeSpan? Eta
    {
        get
        {
            if (Status != TransferStatus.Transferring || _speed < 50_000) return null;
            return TimeSpan.FromSeconds(Math.Max(0, TotalBytes - TransferredBytes) / _speed);
        }
    }

    public IReadOnlyList<double> SpeedHistoryMBps
    {
        get { lock (_lock) return _history.Take(_historyCount).ToArray(); }
    }

    public Task PauseAsync() => PauseHook?.Invoke() ?? Task.CompletedTask;
    public Task ResumeAsync() => ResumeHook?.Invoke() ?? Task.CompletedTask;
    public Task CancelAsync() => CancelHook?.Invoke() ?? Task.CompletedTask;

    // ------------------------------------------------------------------------------ internals

    internal void SetManifest(List<FileProgress> files, long total, string title)
    {
        Files = files; FileCount = files.Count; TotalBytes = total; Title = title;
        _trimmed = null;
        Raise();
    }

    internal void AddBytes(long n) => Interlocked.Add(ref _bytes, n);
    internal void SetBytes(long n) { Interlocked.Exchange(ref _bytes, n); _lastSampleBytes = n; }

    internal void SetStatus(TransferStatus s, string? error = null)
    {
        var now = DateTime.UtcNow;
        if (s == TransferStatus.Paused) _pausedAtUtc ??= now;
        else if (_pausedAtUtc is { } p) { _pausedTotal += now - p; _pausedAtUtc = null; }
        if (s == TransferStatus.Transferring) TransferStartedUtc ??= now;
        Status = s;
        Error = error;
        if (s == TransferStatus.Transferring) { StartSampler(); }
        if (IsFinished || s == TransferStatus.Interrupted)
        {
            EndedUtc = DateTime.UtcNow;
            StopSampler();
            _speed = 0;
        }
        else EndedUtc = null;
        Raise();
    }

    internal void Raise() => Updated?.Invoke(this);

    internal void StartSampler()
    {
        lock (_lock)
        {
            if (_sampler != null) return;
            _lastSampleUtc = DateTime.UtcNow;
            _lastSampleBytes = TransferredBytes;
            _sampler = new Timer(_ => Sample(), null, 250, 250);
        }
    }

    internal void StopSampler()
    {
        lock (_lock) { _sampler?.Dispose(); _sampler = null; }
    }

    private void Sample()
    {
        var now = DateTime.UtcNow;
        long bytes = TransferredBytes;
        double dt = (now - _lastSampleUtc).TotalSeconds;
        if (dt <= 0) return;
        double inst = Math.Max(0, bytes - _lastSampleBytes) / dt;
        _speed = _speed <= 0 ? inst : _speed * 0.7 + inst * 0.3;      // light smoothing for a calm graph
        _lastSampleBytes = bytes; _lastSampleUtc = now;
        lock (_lock)
        {
            if (_historyCount < _history.Length) _history[_historyCount++] = _speed / 1_000_000.0;
            else { Array.Copy(_history, 1, _history, 0, _history.Length - 1); _history[^1] = _speed / 1_000_000.0; }
        }
        Raise();
    }

    internal void ResetForRetry()
    {
        StartedUtc = DateTime.UtcNow; EndedUtc = null; Error = null; Note = null; Scanned = 0; _speed = 0;
        TransferStartedUtc = null; _pausedAtUtc = null; _pausedTotal = TimeSpan.Zero;
        lock (_lock) _historyCount = 0;
    }
}
