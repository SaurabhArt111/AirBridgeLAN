namespace AirBridge.Core.Transfer;

public enum TransferDirection { Send, Receive }

public enum TransferStatus
{
    Preparing, Connecting, WaitingForAccept, Transferring, Paused, Completed, Failed, Cancelled, Declined, Interrupted
}

/// <summary><c>Done</c>: complete, but the other side offers no checksum to compare (phones).</summary>
public enum FileStatus { Pending, Transferring, Verifying, Verified, Done, HashMismatch, Failed }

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
    /// <summary>Six-digit code both PCs show; the receiver's person confirms they match.</summary>
    public string? PairingCode { get; set; }

    public long TotalBytes { get; private set; }
    public long TransferredBytes => Interlocked.Read(ref _bytes);
    public int FileCount => Files.Count;
    public int FilesDone => Files.Count(f => f.Status is FileStatus.Verified or FileStatus.Done);
    public int FilesVerified => Files.Count(f => f.Status == FileStatus.Verified);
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

    internal string FailureText()
    {
        var bad = Files.Where(f => f.Status is not (FileStatus.Verified or FileStatus.Done)).ToList();
        string names = string.Join(", ", bad.Take(3).Select(f => f.Path + (f.Error != null ? $" ({f.Error})" : "")));
        return $"{bad.Count} file(s) could not be verified: {names}{(bad.Count > 3 ? ", …" : "")}";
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
        Files = files; TotalBytes = total; Title = title;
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
        StartedUtc = DateTime.UtcNow; EndedUtc = null; Error = null; _speed = 0;
        TransferStartedUtc = null; _pausedAtUtc = null; _pausedTotal = TimeSpan.Zero;
        lock (_lock) _historyCount = 0;
    }
}
