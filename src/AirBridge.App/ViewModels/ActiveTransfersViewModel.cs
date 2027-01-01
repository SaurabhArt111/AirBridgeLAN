using System.Collections.ObjectModel;
using AirBridge.App.Services;

namespace AirBridge.App.ViewModels;

public enum HashBadge { None, Pending, Verified, Failed }

/// <summary>One row in Active Transfers (wraps a Core <see cref="TransferJob"/>).</summary>
public sealed partial class TransferItemViewModel : ObservableObject
{
    private readonly IUiDispatcher _ui;
    private int _pendingUpdate;

    public TransferJob Job { get; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _peerText = "";
    [ObservableProperty] private string _directionGlyph = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private double _progress;                 // 0..100
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _speedText = "";
    [ObservableProperty] private string _etaText = "";
    [ObservableProperty] private string _currentFile = "";
    [ObservableProperty] private string _hashText = "";
    [ObservableProperty] private HashBadge _hashBadge = HashBadge.None;
    [ObservableProperty] private string _pairingText = "";
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isFinished;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private IReadOnlyList<double> _history = Array.Empty<double>();

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PauseCommand))] private bool _canPause;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ResumeCommand))] private bool _canResume;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CancelCommand))] private bool _canCancel;

    public TransferItemViewModel(TransferJob job, IUiDispatcher ui)
    {
        Job = job; _ui = ui;
        job.Updated += OnJobUpdated;
        Update();
    }

    // Core raises Updated from worker threads (≈4×/s); coalesce into at most one pending UI update.
    private void OnJobUpdated(TransferJob _)
    {
        if (Interlocked.Exchange(ref _pendingUpdate, 1) == 1) return;
        _ui.Post(() => { Interlocked.Exchange(ref _pendingUpdate, 0); Update(); });
    }

    public void Update()
    {
        var j = Job;
        Title = j.Title;
        bool send = j.Direction == TransferDirection.Send;
        PeerText = (send ? $"to {j.PeerName}" : $"from {j.PeerName}") + (j.LinkText is "Bluetooth" or "Direct Wi-Fi" ? $", {j.LinkText}" : "");
        DirectionGlyph = send ? "" : "";
        CurrentFile = j.Status is TransferStatus.Transferring or TransferStatus.Paused ? j.CurrentFile : "";

        Progress = j.TotalBytes > 0 ? Math.Min(100.0, j.TransferredBytes * 100.0 / j.TotalBytes) : 0;
        ProgressText = $"{Fmt.Bytes(j.TransferredBytes)} of {Fmt.Bytes(j.TotalBytes)}";
        SpeedText = j.Status == TransferStatus.Transferring ? Fmt.Rate(j.SpeedBytesPerSec) : "";
        EtaText = j.Eta is { } eta ? $"{Fmt.Duration(eta)} left" : "";

        IsPaused = j.Status == TransferStatus.Paused;
        IsError = j.Status is TransferStatus.Failed or TransferStatus.Declined;
        IsActive = j.IsActive;
        IsFinished = j.IsFinished;
        IsIndeterminate = j.Status is TransferStatus.Preparing or TransferStatus.Connecting or TransferStatus.WaitingForAccept;

        StatusText = j.Status switch
        {
            TransferStatus.Preparing => j.Scanned > 0 ? $"Reading the folder: {j.Scanned:N0} files so far" : "Reading files…",
            TransferStatus.Connecting => $"Connecting to {j.PeerName}…",
            TransferStatus.WaitingForAccept => send ? $"Waiting for {j.PeerName} to accept" : "Waiting for you to accept",
            TransferStatus.Transferring => "Transferring",
            TransferStatus.Paused => "Paused",
            TransferStatus.Completed => (j.Elapsed.TotalSeconds >= 1 ? $"Completed in {Fmt.Duration(j.Elapsed)}" : "Completed") + (j.Note != null ? ". " + j.Note : j.AcceptedAlways ? ". Accepted without a question, as you chose for this device" : ""),
            TransferStatus.Failed => "Failed" + (j.Error != null ? " - " + j.Error : ""),
            TransferStatus.Cancelled => "Cancelled" + (j.Error != null ? " - " + j.Error : ""),
            TransferStatus.Declined => "Declined" + (j.Error != null ? " - " + j.Error : ""),
            TransferStatus.Interrupted => "Interrupted - " + (j.Error ?? "press Resume to continue"),
            _ => "",
        };

        // The code that must match on both screens (shown while the receiver is deciding).
        PairingText = send && j.Status == TransferStatus.WaitingForAccept && j.PairingCode != null
            ? $"Confirmation code {j.PairingCode} - it must match the code on {j.PeerName}" + (j.HasOldCode ? ". Update AirBridge there: the code of its version is easier to imitate" : "") : "";
        if (send && j.Status == TransferStatus.WaitingForAccept && j.Kind == PeerKind.Browser) StatusText = $"Ready on the page: tap Download on {j.PeerName}";

        // SHA-256 badge
        var n = j.Count();
        int total = j.FileCount - n.Skipped, ok = n.Verified, done = n.Finished;
        bool phone = j.Kind != PeerKind.AirBridge;
        bool mismatch = n.Mismatch > 0;
        if (total == 0) { HashBadge = HashBadge.None; HashText = ""; }
        else if (mismatch) { HashBadge = HashBadge.Failed; HashText = "SHA-256 mismatch"; }
        else if (n.Failed > 0) { HashBadge = HashBadge.Failed; HashText = "Not every file could be checked"; }
        else if (ok == total) { HashBadge = HashBadge.Verified; HashText = total == 1 ? "SHA-256 verified" : $"SHA-256 verified · {ok:N0} files"; }
        else if (n.Verifying > 0) { HashBadge = HashBadge.Pending; HashText = $"Verifying SHA-256 · {ok:N0}/{total:N0}"; }
        else if (phone && done == total) { HashBadge = HashBadge.Verified; HashText = total == 1 ? "Complete" : $"Complete · {done:N0} files"; }      // no checksum in that protocol: do not claim one
        else if (phone) { HashBadge = HashBadge.Pending; HashText = $"{done:N0}/{total:N0} files"; }
        else { HashBadge = HashBadge.Pending; HashText = $"SHA-256 verified {ok:N0}/{total:N0}"; }

        History = j.SpeedHistoryMBps;
        CanPause = j.CanPause; CanResume = j.CanResume; CanCancel = j.CanCancel;
    }

    [RelayCommand(CanExecute = nameof(CanPause))] private Task PauseAsync() => Job.PauseAsync();
    [RelayCommand(CanExecute = nameof(CanResume))] private Task ResumeAsync() => Job.ResumeAsync();
    [RelayCommand(CanExecute = nameof(CanCancel))] private Task CancelAsync() => Job.CancelAsync();
}

public sealed partial class ActiveTransfersViewModel : ObservableObject
{
    private readonly FileTransferService _transfer;
    private readonly IUiDispatcher _ui;
    private readonly Timer _sampler;
    private readonly List<double> _aggregate = new();

    public ObservableCollection<TransferItemViewModel> Items { get; } = new();
    /// <summary>The two latest, for the quick panel.</summary>
    public ObservableCollection<TransferItemViewModel> Recent { get; } = new();

    /// <summary>What is going on right now, for the top of the Transfer Hub.</summary>
    public ObservableCollection<TransferItemViewModel> Running { get; } = new();
    [ObservableProperty] private bool _hasRunning;

    [ObservableProperty] private bool _hasItems;
    [ObservableProperty] private string _totalSpeedText = "0.0 MB/s";
    [ObservableProperty] private string _peakText = "";
    [ObservableProperty] private string _activeSummary = "No active transfers";
    [ObservableProperty] private IReadOnlyList<double> _graphSamples = Array.Empty<double>();

    public ActiveTransfersViewModel(FileTransferService transfer, IUiDispatcher ui)
    {
        _transfer = transfer; _ui = ui;
        _transfer.JobAdded += job => _ui.Post(() => Add(job));
        foreach (var j in _transfer.Jobs) Add(j);
        _sampler = new Timer(_ => _ui.Post(Sample), null, Timeout.Infinite, Timeout.Infinite);
    }

    private void Add(TransferJob job)
    {
        if (Items.Any(i => i.Job == job)) return;
        Items.Insert(0, new TransferItemViewModel(job, _ui));
        bool active = job.IsActive;
        job.Updated += j =>
        {
            if (j.IsActive && !_sampling) _ui.Post(StartSampling);
            if (j.IsActive != active) { active = j.IsActive; _ui.Post(SyncRunning); }
        };
        StartSampling();
        SyncRunning();
        SyncRecent();
        HasItems = true;
        NewTransfer?.Invoke();
    }

    private void SyncRunning()
    {
        foreach (var gone in Running.Where(r => !r.Job.IsActive || !Items.Contains(r)).ToList()) Running.Remove(gone);
        foreach (var i in Items.Where(i => i.Job.IsActive && !Running.Contains(i))) Running.Insert(0, i);
        HasRunning = Running.Count > 0;
    }

    private void SyncRecent()
    {
        Recent.Clear();
        foreach (var i in Items.Take(2)) Recent.Add(i);
    }

    public event Action? NewTransfer;

    // The graph only moves while something is being transferred; nothing ticks the rest of the time.
    private volatile bool _sampling;
    private void StartSampling()
    {
        if (_sampling) return;
        _sampling = true;
        _sampler.Change(500, 500);
    }

    private void Sample()
    {
        double bps = Items.Where(i => i.Job.Status == TransferStatus.Transferring).Sum(i => i.Job.SpeedBytesPerSec);
        _aggregate.Add(bps / 1e6);
        if (_aggregate.Count > 120) _aggregate.RemoveAt(0);
        GraphSamples = _aggregate.ToArray();
        TotalSpeedText = Fmt.Rate(bps);
        double peak = _aggregate.Count > 0 ? _aggregate.Max() : 0;
        PeakText = peak > 0 ? $"Peak {peak:0.0} MB/s" : "";
        int active = Items.Count(i => i.IsActive);
        ActiveSummary = active == 0 ? (HasItems ? "No transfers running" : "No active transfers")
                                    : $"{active} transfer{(active == 1 ? "" : "s")} running";
        if (active == 0) { _sampling = false; _sampler.Change(Timeout.Infinite, Timeout.Infinite); }
    }

    [RelayCommand]
    private void ClearFinished()
    {
        _transfer.RemoveFinishedJobs();
        foreach (var i in Items.Where(i => i.IsFinished).ToList()) Items.Remove(i);
        SyncRecent();
        HasItems = Items.Count > 0;
    }
}
