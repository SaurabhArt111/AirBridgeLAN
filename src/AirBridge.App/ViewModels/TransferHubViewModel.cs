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
    /// <summary>Files that are dropped or browsed go here without asking.</summary>
    [ObservableProperty] private bool _isFavorite;

    public PeerViewModel(Peer p) { DeviceId = p.DeviceId; Model = p; Update(p); }

    public void Update(Peer p)
    {
        Model = p;
        Name = p.Name; Os = p.Os; Address = p.Address.ToString(); Link = p.LinkDescription;
        Initials = MakeInitials(p.Name);
        LinkGlyph = p.Kind == PeerKind.LocalSend ? (p.DeviceType == "mobile" ? "\uE8EA" : "\uE977") : p.LinkDescription.StartsWith("Wi-Fi", StringComparison.OrdinalIgnoreCase) ? "" : "";
    }

    private static string MakeInitials(string name)
    {
        var parts = name.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        return parts.Length == 1 ? parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant()
                                 : $"{parts[0][0]}{parts[1][0]}".ToUpperInvariant();
    }
}

/// <summary>Transfer Hub: discovered PCs and phones, the "radar", and sending files, folders and text to them.</summary>
public sealed partial class TransferHubViewModel : ObservableObject
{
    private readonly PeerDiscoveryService _discovery;
    private readonly LocalSendService _phones;
    private readonly FileTransferService _transfer;
    private readonly SettingsStore _settings;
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
    /// <summary>Advice that appears when nothing was found for a while.</summary>
    [ObservableProperty] private string _searchHint = "";
    private string? _pendingText;

    public event Action? TransferStarted;

    public TransferHubViewModel(ShellViewModel shell, PeerDiscoveryService discovery, LocalSendService phones, FileTransferService transfer, SettingsStore settings, IUiDispatcher ui)
    {
        Shell = shell; _discovery = discovery; _phones = phones; _transfer = transfer; _settings = settings; _ui = ui;
        _phones.PeersChanged += () => _ui.Post(SyncPeers);
        _discovery.PeersChanged += () => _ui.Post(SyncPeers);
        Shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.IsActive)) { IsSearching = Shell.IsActive && !HasPeers; if (!Shell.IsActive) SyncPeers(); }
        };
    }

    partial void OnIsSearchingChanged(bool value)
    {
        SearchHint = "";
        if (value) _ = HintLaterAsync();
    }

    private int _searches;
    private async Task HintLaterAsync()
    {
        int mine = ++_searches;
        await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(true);
        if (mine == _searches && IsSearching)
            SearchHint = "Still nothing? Phone hotspots, guest and office Wi-Fi often keep devices apart. Use a cable or your own router, or add the device by its address.";
    }

    private void SyncPeers()
    {
        // A PC with AirBridge answers both ways; show it once, with the faster and resumable protocol.
        var pcs = _discovery.Peers;
        var current = pcs.Concat(_phones.Peers.Where(p => pcs.All(c => !string.Equals(c.Fingerprint, p.Fingerprint, StringComparison.OrdinalIgnoreCase)))).ToList();
        // Remove vanished peers, update known ones in place (keeps the UI from flickering), add new ones.
        foreach (var gone in Peers.Where(p => current.All(c => c.DeviceId != p.DeviceId)).ToList()) Peers.Remove(gone);
        foreach (var p in current)
        {
            var existing = Peers.FirstOrDefault(x => x.DeviceId == p.DeviceId);
            if (existing == null) Peers.Add(new PeerViewModel(p)); else existing.Update(p);
        }
        foreach (var p in Peers) p.IsFavorite = p.DeviceId == _settings.Current.FavoriteDeviceId;
        HasPeers = Peers.Count > 0;
        IsSearching = Shell.IsActive && !HasPeers;
    }

    public void ToggleFavorite(PeerViewModel peer)
    {
        _settings.Current.FavoriteDeviceId = peer.IsFavorite ? "" : peer.DeviceId;
        _settings.Save();
        foreach (var p in Peers) p.IsFavorite = p.DeviceId == _settings.Current.FavoriteDeviceId;
        Message = peer.IsFavorite ? $"Files you drop or browse now go straight to {peer.Name}. They still have to accept." : "Files wait until you choose a device again.";
    }

    /// <summary>For networks that block discovery: contacts one address directly.</summary>
    public async Task AddByAddressAsync(string text)
    {
        if (!Shell.IsActive) { Message = "Start Transfer Mode first."; return; }
        if (!System.Net.IPAddress.TryParse(text.Trim(), out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || text.Count(c => c == '.') != 3)
        {
            Message = "That is not an address like 192.168.1.20."; return;
        }
        Message = $"Contacting {address}…";
        _discovery.Probe(address);
        bool Found() => Peers.Any(p => p.Address == address.ToString());
        await _phones.ProbeAsync(address).ConfigureAwait(true);
        for (int i = 0; i < 6 && !Found(); i++) await Task.Delay(500).ConfigureAwait(true);
        Message = Found() ? "" :
            $"No answer from {address}. Is Transfer Mode (or the LocalSend app) open there, on the same network? This network may also keep its devices apart.";
    }

    // ------------------------------------------------------------------------------------ sending

    /// <summary>Drop on a specific PC.</summary>
    public bool SendTo(PeerViewModel peer, IReadOnlyList<string> paths)
    {
        var valid = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (valid.Count == 0) { Message = "Nothing to send - those items are not regular files or folders."; return false; }
        if (!Shell.IsActive) { Message = "Start Transfer Mode first."; return false; }

        _transfer.Send(PeerEndpoint.From(peer.Model), valid);
        Message = $"Sending {Fmt.Items(valid.Count)} to {peer.Name} - waiting for them to accept…";
        TransferStarted?.Invoke();
        return true;
    }

    /// <summary>Dropped / browsed items with no target device yet.</summary>
    public void SetPending(IEnumerable<string> paths, bool autoSend = true)
    {
        _pendingText = null;
        PendingPaths.Clear();
        foreach (var p in paths.Where(p => File.Exists(p) || Directory.Exists(p))) PendingPaths.Add(p);
        HasPending = PendingPaths.Count > 0;
        PendingSummary = HasPending ? $"{Fmt.Items(PendingPaths.Count)} ready - choose a device:" : "";
        PendingNames = string.Join("\n", PendingPaths.Take(3).Select(p => Path.GetFileName(Path.TrimEndingDirectorySeparator(p)) is { Length: > 0 } n ? n : p))
                       + (PendingPaths.Count > 3 ? $"\n… and {PendingPaths.Count - 3:N0} more" : "");
        if (!HasPending) return;
        if (!Shell.IsActive) { Message = "Start Transfer Mode, then choose the receiving device."; return; }
        if (!autoSend) return;
        if (Peers.FirstOrDefault(p => p.IsFavorite) is { } favorite) SendPendingTo(favorite);
        else if (Peers.Count == 1) SendPendingTo(Peers[0]);
    }

    /// <summary>Pasted text or link.</summary>
    public void SetPendingText(string text)
    {
        PendingPaths.Clear();
        _pendingText = text; HasPending = true;
        PendingSummary = "Text ready - choose a device:";
        PendingNames = text.Trim() is { Length: > 120 } t ? t[..120] + "…" : text.Trim();
        if (!Shell.IsActive) Message = "Start Transfer Mode, then choose the receiving device.";
    }

    [RelayCommand]
    private void SendPendingTo(PeerViewModel? peer)
    {
        if (peer != null && _pendingText != null)
        {
            if (!Shell.IsActive) { Message = "Start Transfer Mode first."; return; }
            _transfer.SendText(PeerEndpoint.From(peer.Model), _pendingText);
            ClearPending();
            TransferStarted?.Invoke();
            return;
        }
        if (peer == null || PendingPaths.Count == 0) return;
        if (SendTo(peer, PendingPaths.ToList())) ClearPending();
    }

    [RelayCommand]
    private void ClearPending()
    {
        _pendingText = null; PendingPaths.Clear(); HasPending = false; PendingSummary = PendingNames = "";
    }
}
