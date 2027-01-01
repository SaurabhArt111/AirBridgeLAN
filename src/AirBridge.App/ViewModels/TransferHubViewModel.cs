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
    /// <summary>Has a place on the inner disc.</summary>
    [ObservableProperty] private bool _isFavorite;
    /// <summary>Files that are dropped or browsed go here without asking.</summary>
    [ObservableProperty] private bool _isDefault;
    /// <summary>A favorite that is not here at the moment.</summary>
    public bool IsAway { get; set; }
    public double Presence => IsAway ? 0.45 : 1;
    /// <summary>Second line under the name: the connection, or what is going on.</summary>
    [ObservableProperty] private string _status = "";
    /// <summary>Everything else, for the tooltip and the menu.</summary>
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isWaiting;
    /// <summary>It announces itself, but nothing gets through to it.</summary>
    [ObservableProperty] private bool _isBlocked;
    [ObservableProperty] private double _progress;
    /// <summary>Only sending right now: nothing can be sent back to it.</summary>
    public bool IsGuest => DeviceId.StartsWith("guest:", StringComparison.Ordinal);
    /// <summary>A browser on a phone gets a new identity with every visit.</summary>
    public bool CanBeFavorite => !IsGuest && Model.Kind != PeerKind.Browser;

    public void ShowJob(TransferJob? j)
    {
        IsBusy = j != null;
        IsWaiting = j?.Status is TransferStatus.Preparing or TransferStatus.Connecting or TransferStatus.WaitingForAccept;
        Progress = j is { TotalBytes: > 0 } ? Math.Min(100, j.TransferredBytes * 100.0 / j.TotalBytes) : 0;
        Status = j == null ? IsBlocked ? "Lets nothing in" : Link : j.Status switch
        {
            TransferStatus.WaitingForAccept => j.Direction == TransferDirection.Send ? "Waiting for them" : "Waiting for you",
            TransferStatus.Transferring => $"{Progress:0} %, {Fmt.Rate(j.SpeedBytesPerSec)}",
            TransferStatus.Paused => "Paused",
            _ => "Connecting…",
        };
    }

    /// <summary>A favorite that is away.</summary>
    public static PeerViewModel Away(FavoriteDevice f) =>
        new(new Peer { Kind = f.Kind, DeviceId = f.Id, Name = f.Name, DeviceType = f.DeviceType, LinkDescription = "Not here right now" }) { IsAway = true, IsFavorite = true };

    public PeerViewModel(Peer p) { DeviceId = p.DeviceId; Model = p; Update(p); }

    public void Update(Peer p)
    {
        Model = p;
        Name = p.Name; Os = p.Os; Address = p.Address.Equals(System.Net.IPAddress.None) ? "" : p.Address.ToString(); Link = p.LinkDescription;
        Initials = MakeInitials(p.Name);
        LinkGlyph = p.Kind != PeerKind.AirBridge ? (p.DeviceType == "mobile" ? "\uE8EA" : "\uE977") : p.LinkDescription.StartsWith("Wi-Fi", StringComparison.OrdinalIgnoreCase) ? "\uE701" : "\uE839";
        Details = string.Join("\n", new[] { p.Name, p.Os, p.LinkDescription, Address }.Where(x => x.Length > 0).Distinct());
        if (!IsBusy) Status = p.Reachable == false ? "Lets nothing in" : Link;
        IsBlocked = p.Reachable == false;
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
    private readonly QuickShareService _quickShare;
    private readonly WebPageService _page;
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
    /// <summary>A phone nearby is about to share something.</summary>
    [ObservableProperty] private string _shareHint = "";
    private string? _pendingText;
    public const int MaxFavorites = FavoriteDevice.Max;
    /// <summary>On the inner disc; also those that are away.</summary>
    public ObservableCollection<PeerViewModel> Favorites { get; } = new();
    /// <summary>Everybody else who is here.</summary>
    public ObservableCollection<PeerViewModel> Others { get; } = new();
    [ObservableProperty] private string _allDevicesText = "All devices";
    public string ThisPc { get; } = Environment.MachineName;
    /// <summary>Chosen in the right-click menu, but not here yet.</summary>
    private string _waitingFor = "";

    /// <summary>Devices that found no seat on the radar.</summary>
    public ObservableCollection<PeerViewModel> MorePeers { get; } = new();
    [ObservableProperty] private bool _hasMorePeers;
    /// <summary>Which end of the cable is slow, and what to do about it.</summary>
    [ObservableProperty] private string _linkAdvice = "";
    /// <summary>A PC is there but does not let AirBridge in: what to do on it.</summary>
    [ObservableProperty] private string _blockedAdvice = "";
    /// <summary>The page for phones without an app is being served.</summary>
    [ObservableProperty] private bool _isPageOpen;

    public event Action? TransferStarted;

    public TransferHubViewModel(ShellViewModel shell, PeerDiscoveryService discovery, LocalSendService phones, QuickShareService quickShare, WebPageService page, FileTransferService transfer, SettingsStore settings, IUiDispatcher ui)
    {
        Shell = shell; _discovery = discovery; _phones = phones; _quickShare = quickShare; _page = page; _transfer = transfer; _settings = settings; _ui = ui;
        _phones.PeersChanged += () => _ui.Post(SyncPeers);
        _discovery.PeersChanged += () => _ui.Post(SyncPeers);
        _quickShare.PeersChanged += () => _ui.Post(SyncPeers);
        _page.Changed += () => _ui.Post(() => { IsPageOpen = _page.IsOpen; SyncPeers(); });
        _transfer.JobAdded += job =>
        {
            int pending = 0;
            void Show()
            {
                if (Interlocked.Exchange(ref pending, 1) == 1) return;
                _ui.Post(() => { Interlocked.Exchange(ref pending, 0); ShowJobs(); });
            }
            job.Updated += _ => Show();
            Show();
        };
        Shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.IsActive)) { if (Message.StartsWith("Start Transfer Mode", StringComparison.Ordinal)) Message = ""; PowerSaver.Update(); IsSearching = Shell.IsActive && !HasPeers; SyncPeers(); }
            if (e.PropertyName is nameof(ShellViewModel.SpeedHint)) SyncPeers();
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
            SearchHint = "Still nothing? The other PC needs AirBridge with Transfer Mode on. Guest and office Wi-Fi often keep devices apart; a cable or your own router always works."
                + (_settings.Current.NearbyEnabled && _settings.Current.QuickShareEnabled && !_quickShare.IsNearbyOn ? " Turn Bluetooth on to find Android phones that are not in the same Wi-Fi as well." : "");
    }

    private const string NearbyGuest = "guest:nearby";

    private static bool Matches(Peer p, TransferJob j) =>
        p.DeviceId == "guest:" + j.Id.ToString("N") || (j.PeerDeviceId != null ? j.PeerDeviceId == p.DeviceId : j.Kind == p.Kind && (j.PeerAddress == p.Address.ToString() || j.PeerName == p.Name));

    /// <summary>
    /// A phone that sends with Quick Share is not in the list of devices: it only receives while its Quick Share screen is open. It gets a
    /// place for as long as it sends, and so does a phone that has its share sheet open but has not chosen this PC yet.
    /// </summary>
    private List<Peer> Guests(List<Peer> known)
    {
        var guests = _transfer.Jobs.Where(j => j.IsActive && j.Direction == TransferDirection.Receive && !known.Any(p => Matches(p, j)))
            .Select(j => new Peer { Kind = j.Kind, DeviceId = "guest:" + j.Id.ToString("N"), Name = j.PeerName, DeviceType = j.Kind == PeerKind.AirBridge ? "desktop" : "mobile", LinkDescription = j.LinkText }).ToList();
        if (guests.Count == 0 && _quickShare.SomebodyShares) guests.Add(new Peer { Kind = PeerKind.QuickShare, DeviceId = NearbyGuest, Name = "A phone nearby", DeviceType = "mobile", LinkDescription = "Quick Share is open" });
        return guests;
    }

    private void SyncPeers()
    {
        // A PC with AirBridge answers both ways; show it once, with the faster and resumable protocol.
        var pcs = _discovery.Peers;
        var current = pcs.Concat(_phones.Peers.Where(p => pcs.All(c => !string.Equals(c.Fingerprint, p.Fingerprint, StringComparison.OrdinalIgnoreCase))))
            .Concat(_quickShare.Peers.Where(p => pcs.All(c => !c.Address.Equals(p.Address) && !(p.Mac != null && c.Name == p.Name)))).Concat(_page.Peers).ToList();
        current.AddRange(Guests(current));
        ShareHint = current.Any(p => p.DeviceId == NearbyGuest) ? $"A phone nearby has Quick Share open. Choose \"{Environment.MachineName}\" in its list to send to this PC." : "";
        // Remove vanished peers, update known ones in place (keeps the UI from flickering), add new ones.
        foreach (var gone in Peers.Where(p => current.All(c => c.DeviceId != p.DeviceId)).ToList()) Peers.Remove(gone);
        foreach (var p in current)
        {
            var existing = Peers.FirstOrDefault(x => x.DeviceId == p.DeviceId);
            if (existing == null) Peers.Add(new PeerViewModel(p)); else existing.Update(p);
        }
        HasPeers = Peers.Count > 0;
        SyncFavorites();
        var more = Others.Skip(Controls.RadarView.Seats).ToList();
        if (!more.SequenceEqual(MorePeers)) { MorePeers.Clear(); foreach (var p in more) MorePeers.Add(p); }
        HasMorePeers = more.Count > 0;
        IsSearching = Shell.IsActive && !HasPeers;
        LinkAdvice = Shell.IsActive && Shell.LinkGlyph != "\uE701" && Peers.Where(p => p.Model.Kind == PeerKind.AirBridge).Select(p => LinkInfo.SlowPeerHint(p.Name, p.Link)).FirstOrDefault(h => h.Length > 0) is { } hint
            ? hint : Shell.IsSlowLink ? Shell.SpeedHint : "";
        BlockedAdvice = Shell.IsActive && Peers.FirstOrDefault(p => p.IsBlocked) is { } b
            ? $"{b.Name} is in this network, but it lets no connection in and could not connect to this PC either, so nothing can be sent to it. On that PC, install AirBridge 1.6 with its Setup and leave \"Allow AirBridge in Windows Firewall\" ticked. If another antivirus is installed there (McAfee, Norton...), allow AirBridge in it too."
            : "";
        ShowJobs();
        WriteMenuList();
        SendToWaiting();
    }

    private void SyncFavorites()
    {
        var saved = _settings.Current.Favorites;
        // Until 1.5 there was one favorite, and it only meant "send here without asking".
        if (_settings.Current.FavoriteDeviceId.Length > 0 && saved.Count == 0 && Peers.FirstOrDefault(p => p.DeviceId == _settings.Current.FavoriteDeviceId) is { } old && Remember(old)) _settings.Save();

        var disc = saved.Select(f => Peers.FirstOrDefault(p => f.Is(p.Model)) ?? Favorites.FirstOrDefault(p => p.IsAway && f.Is(p.Model)) ?? PeerViewModel.Away(f)).Distinct().ToList();
        for (int i = 0; i < disc.Count; i++)                                     // in place: the others keep their seats without a flicker
            if (i >= Favorites.Count) Favorites.Add(disc[i]); else if (Favorites[i] != disc[i]) Favorites[i] = disc[i];
        while (Favorites.Count > disc.Count) Favorites.RemoveAt(Favorites.Count - 1);
        foreach (var p in Peers) { p.IsFavorite = disc.Contains(p); p.IsDefault = p.DeviceId == _settings.Current.FavoriteDeviceId; }

        foreach (var gone in Others.Where(p => p.IsFavorite || !Peers.Contains(p)).ToList()) Others.Remove(gone);
        foreach (var p in Peers.Where(p => !p.IsFavorite && !Others.Contains(p))) Others.Add(p);
        AllDevicesText = Peers.Count(p => !p.IsGuest) is > 0 and var n ? $"All devices ({n})" : "All devices";
    }

    private bool Remember(PeerViewModel p)
    {
        if (!p.CanBeFavorite || _settings.Current.Favorites.Count >= MaxFavorites) return false;
        _settings.Current.Favorites.Add(new FavoriteDevice { Id = p.DeviceId, Name = p.Name, Kind = p.Model.Kind, DeviceType = p.Model.DeviceType });
        return true;
    }

    private string _menuList = "-";

    /// <summary>What "Send with AirBridge" in the right-click menu offers: who is here, or the favorites while nobody looks.</summary>
    private void WriteMenuList()
    {
        static string Line(string id, bool phone, string name) => $"{id.Replace('\t', ' ').Replace('\n', ' ')}\t{(phone ? "phone" : "pc")}\t{name.Replace('\t', ' ').Replace('\n', ' ')}\n";
        var here = Peers.Where(p => !p.IsGuest && !p.IsBlocked).OrderByDescending(p => p.IsFavorite).Select(p => Line(p.DeviceId, p.Model.DeviceType == "mobile", p.Name));
        var away = Favorites.Where(p => p.IsAway).Select(p => Line(p.DeviceId, p.Model.DeviceType == "mobile", p.Name));
        string list = string.Concat(here.Concat(Shell.IsActive ? Array.Empty<string>() : away).Take(10));
        if (list == _menuList) return;
        _menuList = list;
        _ = Task.Run(() =>
        {
            try
            {
                string temp = AppPaths.MenuDevicesFile + ".tmp";
                File.WriteAllText(temp, list, new System.Text.UTF8Encoding(false));
                File.Move(temp, AppPaths.MenuDevicesFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _menuList = "-"; }
        });
    }

    /// <summary>A device was chosen in the right-click menu: send at once, or as soon as it is here. It still has to accept.</summary>
    public void SendPendingWhenHere(string deviceId)
    {
        _waitingFor = deviceId;
        SendToWaiting();
        if (_waitingFor.Length == 0) return;
        string name = _settings.Current.Favorites.FirstOrDefault(f => f.Id == deviceId)?.Name ?? "the device";
        Message = $"Looking for {name}. The files are sent as soon as it is here; or choose another device.";
    }

    private void SendToWaiting()
    {
        if (_waitingFor.Length == 0) return;
        if (!HasPending) { _waitingFor = ""; return; }
        if (!Shell.IsActive || Peers.FirstOrDefault(p => p.DeviceId == _waitingFor || _settings.Current.Favorites.Any(f => f.Id == _waitingFor && f.Is(p.Model))) is not { IsGuest: false } peer) return;
        _waitingFor = "";
        if (Message.StartsWith("Looking for", StringComparison.Ordinal)) Message = "";
        _ui.Post(() => SendPendingTo(peer));
    }

    /// <summary>"Search again" in the list of all devices.</summary>
    public void SearchAgain() { _discovery.SearchNow(); PowerSaver.Update(); }

    /// <summary>Progress around the avatars.</summary>
    private void ShowJobs()
    {
        var shown = Peers.Where(p => p.IsGuest).Select(p => p.DeviceId);
        if (!Guests(Peers.Where(p => !p.IsGuest).Select(p => p.Model).ToList()).Select(g => g.DeviceId).ToHashSet().SetEquals(shown)) { SyncPeers(); return; }
        if (Peers.Count == 0) return;
        var active = _transfer.Jobs.Where(j => j.IsActive).ToList();
        foreach (var p in Peers) p.ShowJob(active.LastOrDefault(j => Matches(p.Model, j)));
    }

    /// <summary>Starts serving the page for phones. Returns the reason if that is not possible.</summary>
    public string OpenPage()
    {
        if (_page.IsOpen) return "";
        try { _page.Open(_settings.Current.PagePort); return _page.Address.Length > 0 ? "" : "This PC is not connected. Join the Wi-Fi that the phone uses."; }
        catch (System.Net.Sockets.SocketException) { return $"The page could not be opened: port {_settings.Current.PagePort} is in use on this PC. Change it in Settings."; }
    }

    [RelayCommand]
    private void ClearMessage() => Message = "";

    [RelayCommand]
    private Task ClosePageAsync() => _page.StopAsync();

    public void ToggleFavorite(PeerViewModel peer)
    {
        if (peer.IsFavorite)
        {
            _settings.Current.Favorites.RemoveAll(f => f.Is(peer.Model));
            if (peer.IsDefault || _settings.Current.FavoriteDeviceId == peer.DeviceId) _settings.Current.FavoriteDeviceId = "";
        }
        else if (!Remember(peer))
        {
            Message = peer.CanBeFavorite ? $"There is room for {MaxFavorites} favorites. Remove one first." : $"{peer.Name} cannot be kept: it is only here for this visit.";
            return;
        }
        _settings.Save();
        SyncPeers();
    }

    /// <summary>"Send here without asking me".</summary>
    public void ToggleDefault(PeerViewModel peer)
    {
        _settings.Current.FavoriteDeviceId = peer.IsDefault ? "" : peer.DeviceId;
        _settings.Save();
        SyncPeers();
        Message = peer.IsDefault ? $"Files you drop or browse now go straight to {peer.Name}. They still have to accept." : "Files wait until you choose a device again.";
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
            $"No answer from {address}. Is Transfer Mode on there (or LocalSend open), in the same network? This network may also keep its devices apart.";
    }

    // ------------------------------------------------------------------------------------ sending

    private static string GuestHint(PeerViewModel peer) => $"{peer.Name} is only sending right now. To send something to it, open Quick Share on it (quick settings) and let everyone nearby share with it.";

    private static string AwayHint(PeerViewModel peer) => $"{peer.Name} is not here right now. " + (peer.Model.Kind == PeerKind.QuickShare ? "Open Quick Share on it." : "Open AirBridge on it, with Transfer Mode on.");

    /// <summary>Drop on a specific PC.</summary>
    public bool SendTo(PeerViewModel peer, IReadOnlyList<string> paths)
    {
        var valid = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (valid.Count == 0) { Message = "Nothing to send - those items are not regular files or folders."; return false; }
        if (!Shell.IsActive) { Message = "Start Transfer Mode first."; return false; }
        if (peer.IsGuest) { Message = GuestHint(peer); return false; }
        if (peer.IsAway) { Message = AwayHint(peer); return false; }

        _transfer.Send(PeerEndpoint.From(peer.Model), valid);
        Message = "";                    // the transfer itself shows how it is going, and how it ended
        TransferStarted?.Invoke();
        return true;
    }

    /// <summary>Dropped / browsed items with no target device yet.</summary>
    public void SetPending(IEnumerable<string> paths, bool autoSend = true)
    {
        _pendingText = null;
        _waitingFor = "";
        PendingPaths.Clear();
        foreach (var p in paths.Where(p => File.Exists(p) || Directory.Exists(p))) PendingPaths.Add(p);
        HasPending = PendingPaths.Count > 0;
        PendingSummary = HasPending ? $"{Fmt.Items(PendingPaths.Count)} ready to send" : "";
        PendingNames = string.Join("\n", PendingPaths.Take(3).Select(p => Path.GetFileName(Path.TrimEndingDirectorySeparator(p)) is { Length: > 0 } n ? n : p))
                       + (PendingPaths.Count > 3 ? $"\n… and {PendingPaths.Count - 3:N0} more" : "");
        if (!HasPending) return;
        if (!Shell.IsActive) { Message = "Start Transfer Mode, then choose the receiving device."; return; }
        if (!autoSend) return;
        if (Peers.FirstOrDefault(p => p.IsDefault) is { } favorite) SendPendingTo(favorite);
        else if (Peers.Where(p => !p.IsGuest).ToList() is [var only]) SendPendingTo(only);
    }

    /// <summary>Pasted text or link.</summary>
    public void SetPendingText(string text)
    {
        PendingPaths.Clear();
        _pendingText = text; HasPending = true;
        PendingSummary = "Text ready to send";
        PendingNames = text.Trim() is { Length: > 120 } t ? t[..120] + "…" : text.Trim();
        if (!Shell.IsActive) Message = "Start Transfer Mode, then choose the receiving device.";
    }

    [RelayCommand]
    private void SendPendingTo(PeerViewModel? peer)
    {
        if (peer != null && _pendingText != null)
        {
            if (!Shell.IsActive) { Message = "Start Transfer Mode first."; return; }
            if (peer.IsGuest) { Message = GuestHint(peer); return; }
            if (peer.IsAway) { Message = AwayHint(peer); return; }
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
        _waitingFor = "";
        _pendingText = null; PendingPaths.Clear(); HasPending = false; PendingSummary = PendingNames = "";
    }
}
