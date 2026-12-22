using System.Collections.ObjectModel;
using AirBridge.App.Services;

namespace AirBridge.App.ViewModels;

public sealed partial class PeerViewModel : ObservableObject
{
    public string DeviceId { get; }
    public Peer Model { get; private set; }

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _os = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private string _link = "";
    [ObservableProperty] private string _initials = "";
    [ObservableProperty] private string _linkGlyph = "";

    public PeerViewModel(Peer p) { DeviceId = p.DeviceId; Model = p; Update(p); }

    public void Update(Peer p)
    {
        Model = p;
        Name = p.Name; Os = p.Os; Address = p.Address.ToString(); Link = p.LinkDescription;
        Initials = MakeInitials(p.Name);
        LinkGlyph = p.LinkDescription.StartsWith("Wi-Fi", StringComparison.OrdinalIgnoreCase) ? "" : "";
    }

    private static string MakeInitials(string name)
    {
        var parts = name.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        return parts.Length == 1 ? parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant()
                                 : $"{parts[0][0]}{parts[1][0]}".ToUpperInvariant();
    }
}

/// <summary>Transfer Hub: discovered PCs, the "radar", and sending files/folders to a PC.</summary>
public sealed partial class TransferHubViewModel : ObservableObject
{
    private readonly PeerDiscoveryService _discovery;
    private readonly FileTransferService _transfer;
    private readonly IUiDispatcher _ui;

    public ShellViewModel Shell { get; }
    public ObservableCollection<PeerViewModel> Peers { get; } = new();
    public ObservableCollection<string> PendingPaths { get; } = new();

    [ObservableProperty] private bool _hasPeers;
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private bool _hasPending;
    [ObservableProperty] private string _pendingSummary = "";
    /// <summary>First few names of the waiting items, one per line.</summary>
    [ObservableProperty] private string _pendingNames = "";
    [ObservableProperty] private string _message = "";

    public event Action? TransferStarted;

    public TransferHubViewModel(ShellViewModel shell, PeerDiscoveryService discovery, FileTransferService transfer, IUiDispatcher ui)
    {
        Shell = shell; _discovery = discovery; _transfer = transfer; _ui = ui;
        _discovery.PeersChanged += () => _ui.Post(SyncPeers);
        Shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.IsActive)) { IsSearching = Shell.IsActive && !HasPeers; if (!Shell.IsActive) SyncPeers(); }
        };
    }

    private void SyncPeers()
    {
        var current = _discovery.Peers;
        // Remove vanished peers, update known ones in place (keeps the UI from flickering), add new ones.
        foreach (var gone in Peers.Where(p => current.All(c => c.DeviceId != p.DeviceId)).ToList()) Peers.Remove(gone);
        foreach (var p in current)
        {
            var existing = Peers.FirstOrDefault(x => x.DeviceId == p.DeviceId);
            if (existing == null) Peers.Add(new PeerViewModel(p)); else existing.Update(p);
        }
        HasPeers = Peers.Count > 0;
        IsSearching = Shell.IsActive && !HasPeers;
    }

    // ------------------------------------------------------------------------------------ sending

    /// <summary>Drop on a specific PC.</summary>
    public bool SendTo(PeerViewModel peer, IReadOnlyList<string> paths)
    {
        var valid = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (valid.Count == 0) { Message = "Nothing to send - those items are not regular files or folders."; return false; }
        if (!Shell.IsActive) { Message = "Start Transfer Mode first."; return false; }

        _transfer.Send(PeerEndpoint.From(peer.Model), valid);
        Message = $"Sending {valid.Count} item(s) to {peer.Name} - waiting for them to accept…";
        TransferStarted?.Invoke();
        return true;
    }

    /// <summary>Dropped / browsed items with no target PC yet.</summary>
    public void SetPending(IEnumerable<string> paths, bool autoSend = true)
    {
        PendingPaths.Clear();
        foreach (var p in paths.Where(p => File.Exists(p) || Directory.Exists(p))) PendingPaths.Add(p);
        HasPending = PendingPaths.Count > 0;
        PendingSummary = HasPending ? $"{PendingPaths.Count} item(s) ready - choose a PC:" : "";
        PendingNames = string.Join("\n", PendingPaths.Take(3).Select(p => Path.GetFileName(Path.TrimEndingDirectorySeparator(p)) is { Length: > 0 } n ? n : p))
                       + (PendingPaths.Count > 3 ? $"\n… and {PendingPaths.Count - 3:N0} more" : "");
        if (!HasPending) return;
        if (!Shell.IsActive) { Message = "Start Transfer Mode, then choose the receiving PC."; return; }
        if (autoSend && Peers.Count == 1) SendPendingTo(Peers[0]);
    }

    [RelayCommand]
    private void SendPendingTo(PeerViewModel? peer)
    {
        if (peer == null || PendingPaths.Count == 0) return;
        if (SendTo(peer, PendingPaths.ToList())) ClearPending();
    }

    [RelayCommand]
    private void ClearPending()
    {
        PendingPaths.Clear(); HasPending = false; PendingSummary = PendingNames = "";
    }
}
