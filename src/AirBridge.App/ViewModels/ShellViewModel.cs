using System.Collections.ObjectModel;
using AirBridge.App.Services;

namespace AirBridge.App.ViewModels;

public enum StatusKind { Protected, Active, Busy, Error }

public sealed record ChangeLine(string Label, string Before, string After);

/// <summary>App-wide state: Transfer Mode on/off, what Windows settings are currently changed, and the Stop &amp; Revert command.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly TransferModeController _controller;
    private readonly IUiDispatcher _ui;
    private readonly SettingsStore _settings;
    private readonly Timer _clock, _network;
    private bool _watched;

    public ObservableCollection<ChangeLine> AppliedChanges { get; } = new();
    public ObservableCollection<AdapterCandidate> Adapters { get; } = new();

    [ObservableProperty] private StatusKind _statusKind = StatusKind.Protected;
    [ObservableProperty] private string _statusText = "Protected / Default";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ActivateCommand))] private bool _canStart = true;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StopAndRevertCommand))] private bool _canRevert;

    /// <summary>Active without having changed anything in Windows.</summary>
    [ObservableProperty] private bool _isLight;
    /// <summary>The banner with "Stop &amp; Revert": only while there is something to put back.</summary>
    [ObservableProperty] private bool _showBanner;
    /// <summary>What starting is going to do on this PC.</summary>
    [ObservableProperty] private string _startHint = "";

    [ObservableProperty] private string _adapterText = "";
    [ObservableProperty] private string _localIpText = "";
    [ObservableProperty] private string _subnetText = "";
    [ObservableProperty] private string _linkBadge = "";
    /// <summary>"Ethernet, 192.168.137.21"</summary>
    [ObservableProperty] private string _linkDetail = "";
    /// <summary>"about 12 MB/s"</summary>
    [ObservableProperty] private string _linkRate = "";
    [ObservableProperty] private string _linkGlyph = "\uE839";
    [ObservableProperty] private bool _isSlowLink;
    /// <summary>No cable and no Wi-Fi.</summary>
    [ObservableProperty] private bool _isOffline;
    /// <summary>What the active link can deliver in MB/s, in plain words.</summary>
    [ObservableProperty] private string _speedHint = "";
    [ObservableProperty] private string _autoRevertText = "";
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private bool _showRecoveryNotice;
    [ObservableProperty] private string _lockTitle = "";
    [ObservableProperty] private string _lockDetail = "";
    [ObservableProperty] private string _lockGlyph = "";
    [ObservableProperty] private bool _hasMultipleAdapters;
    [ObservableProperty] private AdapterCandidate? _selectedAdapter;

    public ShellViewModel(TransferModeController controller, SettingsStore settings, IUiDispatcher ui)
    {
        _controller = controller; _ui = ui; _settings = settings;
        _controller.Changed += () => _ui.Post(Refresh);
        _clock = new Timer(_ => _ui.Post(UpdateCountdown), null, Timeout.Infinite, Timeout.Infinite);
        // Plugging in a cable or joining a Wi-Fi shows up by itself.
        _network = new Timer(_ => _ui.Post(OnNetworkChanged), null, Timeout.Infinite, Timeout.Infinite);
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => _network.Change(1500, Timeout.Infinite);
        Refresh();
        _ = CheckPermissionAsync();
    }

    public async Task CheckPermissionAsync()
    {
        bool allowed = await Task.Run(FirewallService.IsPermanentlyAllowed).ConfigureAwait(true) && !_settings.Current.ForceTransferSubnet;
        StartHint = allowed
            ? "Setup has already allowed AirBridge in Windows Firewall, for your local networks. Starting changes nothing in Windows and asks for nothing."
            : "Starting temporarily sets the network to Private, gives a direct cable a private address if there is no router, and opens firewall rules for this network only. Windows asks for permission, and everything is put back when you stop. To skip that question, allow AirBridge permanently in Settings.";
    }

    /// <summary>Somebody can see the countdown; otherwise nothing has to tick.</summary>
    public bool IsWatched
    {
        get => _watched;
        set
        {
            if (_watched == value) return;
            _watched = value;
            SetClock();
            UpdateCountdown();
            OnPropertyChanged(nameof(IsWatched));
        }
    }

    private void SetClock()
    {
        int ms = _watched && IsActive ? 1000 : Timeout.Infinite;
        _clock.Change(ms, ms);
    }

    // ------------------------------------------------------------------------------------ commands

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task ActivateAsync() => StartAsync();

    public async Task StartAsync()
    {
        ShowRecoveryNotice = false;
        RefreshAdapters();
        if (IsOffline) { _controller.DismissError(); Refresh(); return; }          // say so without asking for permission first
        await _controller.ActivateAsync(SelectedAdapter?.Id).ConfigureAwait(true);
        Refresh();
    }

    /// <summary>The prominent "Stop &amp; Revert to Default" button.</summary>
    [RelayCommand(CanExecute = nameof(CanRevert))]
    private async Task StopAndRevertAsync()
    {
        await _controller.DeactivateAsync("stopped by user").ConfigureAwait(true);
        Refresh();
        RefreshAdapters();
        _ = CheckPermissionAsync();
    }

    [RelayCommand]
    private void DismissRecoveryNotice() => ShowRecoveryNotice = false;

    public void RefreshAdapters()
    {
        if (IsActive || IsBusy) return;
        var list = _controller.DetectAdapters();
        string? keep = SelectedAdapter?.Id;
        Adapters.Clear();
        foreach (var a in list) Adapters.Add(a);
        HasMultipleAdapters = Adapters.Count > 1;
        SelectedAdapter = Adapters.FirstOrDefault(a => a.Id == keep) ?? Adapters.FirstOrDefault();
        IsOffline = Adapters.Count == 0;
    }

    private void OnNetworkChanged()
    {
        if (IsActive) { _controller.RefreshConnection(); return; }
        if (IsBusy) return;
        bool was = IsOffline;
        RefreshAdapters();
        if (was && !IsOffline && _controller.State == TransferModeState.Default) _controller.DismissError();       // the reason is gone
    }

    // ------------------------------------------------------------------------------------ state → UI

    public void Refresh()
    {
        var st = _controller.State;
        IsActive = st == TransferModeState.Active;
        IsBusy = st is TransferModeState.Applying or TransferModeState.Reverting;
        IsLight = _controller.IsLight;
        ShowBanner = !IsLight && st is TransferModeState.Active or TransferModeState.Error;
        CanStart = st is TransferModeState.Default;
        CanRevert = st is TransferModeState.Active or TransferModeState.Error;

        (StatusKind, StatusText) = st switch
        {
            TransferModeState.Active => (StatusKind.Active, "Transfer Mode Active"),
            TransferModeState.Applying => (StatusKind.Busy, "Waiting for Windows…"),
            TransferModeState.Reverting => (StatusKind.Busy, "Restoring defaults…"),
            TransferModeState.Error => (StatusKind.Error, "Needs attention - defaults not restored"),
            _ => (StatusKind.Protected, "Protected / Default"),
        };

        var a = _controller.Active;
        AdapterText = a?.AdapterName ?? "";
        LocalIpText = a?.LocalIp ?? "";
        SubnetText = a?.SubnetCidr ?? "";
        LinkBadge = a?.LinkText ?? "";
        LinkDetail = a == null || a.LocalIp.Length == 0 ? "" : $"{a.AdapterName}, {a.LocalIp}";
        if (IsActive) IsOffline = LocalIpText.Length == 0;
        LinkRate = a == null || a.LocalIp.Length == 0 ? "" : LinkInfo.RateText(a.Kind, a.LinkSpeedBps);
        LinkGlyph = a?.Kind == LinkKind.WiFi ? "\uE701" : "\uE839";
        IsSlowLink = a != null && LinkInfo.IsSlow(a.Kind, a.LinkSpeedBps);
        SpeedHint = a == null ? "" : LinkInfo.SpeedHint(a.Kind, a.LinkSpeedBps);
        SetClock();

        ErrorMessage = _controller.LastError ?? "";
        HasError = !string.IsNullOrEmpty(ErrorMessage);
        if (_controller.RecoveredOnStartup && st == TransferModeState.Default && !_recoveryShown)
        {
            ShowRecoveryNotice = true; _recoveryShown = true;
        }

        BuildChangeList();
        UpdateCountdown();
        if (!IsActive && !IsBusy && Adapters.Count == 0) RefreshAdapters();
    }

    private bool _recoveryShown;

    private void BuildChangeList()
    {
        AppliedChanges.Clear();
        var rs = _controller.RecoveryState;
        bool dirty = rs != null && _controller.State != TransferModeState.Default;

        if (!dirty)
        {
            LockGlyph = "";           // lock: everything is at its defaults
            LockTitle = "Windows network settings are at their defaults";
            LockDetail = "AirBridge has not changed any adapter or network profile." + (IsLight ? " It receives through the firewall rule that you allowed; Settings can remove it." : "");
            return;
        }

        var s = rs!.Adapter;
        LockGlyph = _controller.State == TransferModeState.Error ? "" : "";   // unlocked / warning
        LockTitle = _controller.State == TransferModeState.Error
            ? "Some settings could not be restored - press Stop & Revert to retry"
            : "Transfer Mode: settings are temporarily changed";
        LockDetail = $"Adapter '{s.Name}'. A recovery file is on disk, so these are restored even after a crash or power loss.";

        AppliedChanges.Add(new ChangeLine("IP address", s.DescribeIp(),
            rs.ChangedIp ? $"Static {rs.AppliedIp}/{rs.AppliedMask}" : "unchanged"));
        AppliedChanges.Add(new ChangeLine("Network profile", AdapterSnapshot.CategoryName(s.NetworkCategory),
            rs.ChangedCategory ? "Private" : "unchanged"));
        AppliedChanges.Add(new ChangeLine("Firewall", "no AirBridge rules",
            rs.CreatedFirewallRules.Count == 0 ? "-" :
            $"{rs.CreatedFirewallRules.Count} temporary allow rules (TCP {_settings.Current.TransferPort}, UDP {_settings.Current.DiscoveryPort}{(_settings.Current.PhonesEnabled ? $", phones {_settings.Current.PhonesPort}" : "")}{(_settings.Current.QuickShareEnabled ? $", Quick Share {_settings.Current.QuickSharePort}" : "")}, page {_settings.Current.PagePort}) for this subnet only"));
    }

    private void UpdateCountdown()
    {
        if (_controller.State == TransferModeState.Active && _controller.AutoRevertDeadlineUtc is { } d)
        {
            var left = d - DateTime.UtcNow;
            AutoRevertText = left > TimeSpan.Zero ? $"Auto-revert in {Fmt.Duration(left)}" : "Reverting…";
        }
        else AutoRevertText = _controller.State == TransferModeState.Active && _controller.IsLight ? "" : _controller.State == TransferModeState.Active ? "Auto-revert off" : "";
    }
}
