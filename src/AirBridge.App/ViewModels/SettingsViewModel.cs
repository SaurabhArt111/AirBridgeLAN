using System.Collections.ObjectModel;
using AirBridge.App.Services;
using Microsoft.UI.Xaml;

namespace AirBridge.App.ViewModels;

/// <summary>Settings page. Every change is saved immediately (no Save button); the theme change is applied live.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly ThemeService _theme;
    private readonly ShellViewModel _shell;
    private readonly HelperClient _helper;
    private readonly AuditDatabase _audit;
    private readonly TransferModeController _controller;
    private bool _loading = true;

    // 0 = System default, 1 = Light, 2 = Dark  (RadioButtons.SelectedIndex)
    [ObservableProperty] private int _themeIndex;
    [ObservableProperty] private string _downloadFolder = "";
    [ObservableProperty] private double _autoRevertMinutes;
    [ObservableProperty] private double _transferPort;
    [ObservableProperty] private double _discoveryPort;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ManualStreams))] private bool _autoTuneStreams;
    public bool ManualStreams => !AutoTuneStreams;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _autoStartOnShellSend;

    // Windows integration (state comes from Windows itself, not from settings.json)
    [ObservableProperty] private string _menuStatus = "";
    [ObservableProperty] private bool _menuInstalled;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _readyAtStart;
    /// <summary>Comes from Windows Firewall itself.</summary>
    [ObservableProperty] private bool _allowed;
    [ObservableProperty] private bool _integrationReady;
    [ObservableProperty] private string _integrationMessage = "";
    private bool _syncing;

    [ObservableProperty] private double _parallelStreams;
    [ObservableProperty] private double _chunkSizeMiB;
    [ObservableProperty] private bool _forceTransferSubnet;
    [ObservableProperty] private bool _showRestartHint;

    // phones
    [ObservableProperty] private bool _phonesEnabled;
    [ObservableProperty] private double _phonesPort;
    [ObservableProperty] private string _phonesPin = "";
    [ObservableProperty] private bool _quickShareEnabled;
    [ObservableProperty] private bool _nearbyEnabled;
    /// <summary>0 = ask, 1 = turn on, 2 = leave it off.</summary>
    [ObservableProperty] private int _bluetoothIndex;
    [ObservableProperty] private double _quickSharePort;
    [ObservableProperty] private double _pagePort;
    [ObservableProperty] private bool _notifications;

    public string VersionText { get; } = $"Version {typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3)}";

    /// <summary>Devices that may send without asking.</summary>
    public ObservableCollection<PeerRecord> Remembered { get; } = new();
    [ObservableProperty] private bool _hasRemembered;

    public void LoadRemembered()
    {
        Remembered.Clear();
        foreach (var d in _audit.TrustedDevices()) Remembered.Add(d);
        HasRemembered = Remembered.Count > 0;
    }

    public void Forget(PeerRecord device)
    {
        if (string.IsNullOrEmpty(device.Fingerprint)) return;
        _audit.SetTrusted(device.Fingerprint, false);
        _audit.Log(AuditCategory.Security, "DeviceForgotten", $"{device.Hostname} has to be accepted again from now on.");
        LoadRemembered();
    }
    // 0 = everyone (ask), 1 = remembered devices only, 2 = nobody
    [ObservableProperty] private int _receiveFromIndex;
    [ObservableProperty] private bool _sortReceived;
    [ObservableProperty] private bool _markReceived;
    [ObservableProperty] private bool _hotkey;

    [ObservableProperty] private bool _canImport;
    [ObservableProperty] private string _importMessage = "";

    public ElementTheme SelectedTheme => ThemeIndex switch { 1 => ElementTheme.Light, 2 => ElementTheme.Dark, _ => ElementTheme.Default };

    public SettingsViewModel(SettingsStore store, ThemeService theme, ShellViewModel shell, HelperClient helper, AuditDatabase audit, TransferModeController controller)
    {
        _store = store; _theme = theme; _shell = shell; _helper = helper; _audit = audit; _controller = controller;
        Load();
        _loading = false;
    }

    private void Load()
    {
        var s = _store.Current;
        ThemeIndex = s.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        DownloadFolder = s.DownloadFolder;
        AutoRevertMinutes = s.AutoRevertMinutes; ReadyAtStart = s.ReadyAtStart;
        TransferPort = s.TransferPort;
        DiscoveryPort = s.DiscoveryPort;
        ParallelStreams = s.ParallelStreams;
        AutoTuneStreams = s.AutoTuneStreams;
        CloseToTray = s.CloseToTray;
        AutoStartOnShellSend = s.AutoStartOnShellSend;
        ChunkSizeMiB = s.ChunkSizeMiB;
        ForceTransferSubnet = s.ForceTransferSubnet;
        PhonesEnabled = s.PhonesEnabled; PhonesPort = s.PhonesPort; PhonesPin = s.PhonesPin;
        QuickShareEnabled = s.QuickShareEnabled; NearbyEnabled = s.NearbyEnabled; ShowBluetoothChoice(); QuickSharePort = s.QuickSharePort; PagePort = s.PagePort; Notifications = s.Notifications;
        ReceiveFromIndex = s.ReceiveFrom switch { "Trusted" => 1, "Nobody" => 2, _ => 0 };
        SortReceived = s.SortReceived; MarkReceived = s.MarkReceived; Hotkey = s.Hotkey;
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_loading) return;
        _theme.Apply(SelectedTheme);              // live switch - no restart
        Persist();
    }

    partial void OnDownloadFolderChanged(string value) => Persist();
    partial void OnPhonesEnabledChanged(bool value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnPhonesPortChanged(double value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnQuickShareEnabledChanged(bool value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnNearbyEnabledChanged(bool value) { if (_loading) return; Persist(); AppServices.QuickShare.ApplySettings(); PowerSaver.Update(); }
    partial void OnBluetoothIndexChanged(int value) => Persist();
    /// <summary>The choice can also be made in the question itself.</summary>
    public void ShowBluetoothChoice() => BluetoothIndex = _store.Current.BluetoothAtStart switch { "On" => 1, "Off" => 2, _ => 0 };
    partial void OnQuickSharePortChanged(double value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnPagePortChanged(double value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnNotificationsChanged(bool value) => Persist();
    partial void OnPhonesPinChanged(string value) => Persist();
    partial void OnReceiveFromIndexChanged(int value) => Persist();
    partial void OnSortReceivedChanged(bool value) => Persist();
    partial void OnMarkReceivedChanged(bool value) => Persist();
    partial void OnHotkeyChanged(bool value)
    {
        Persist();
        if (!_loading && App.Tray is { } tray && !tray.SetHotkey(value)) IntegrationMessage = "Ctrl+Alt+B is already used by another program.";
    }
    partial void OnReadyAtStartChanged(bool value) => Persist();
    partial void OnAllowedChanged(bool value) { if (!_syncing) _ = ChangeAllowedAsync(value); }

    private async Task ChangeAllowedAsync(bool on)
    {
        IntegrationMessage = "";
        try
        {
            await _helper.SetAllowedAsync(on).ConfigureAwait(true);
            _audit.Log(AuditCategory.Security, on ? "FirewallAllowed" : "FirewallRuleRemoved", on ? "AirBridge may receive in local networks without asking each time." : "The lasting firewall rules were removed.");
            if (!on && _controller.IsLight) await _controller.DeactivateAsync("firewall rule removed").ConfigureAwait(true);
        }
        catch (Exception ex) { IntegrationMessage = ex.Message; }
        await LoadAllowedAsync().ConfigureAwait(true);
        await _shell.CheckPermissionAsync().ConfigureAwait(true);
    }

    private async Task LoadAllowedAsync()
    {
        bool allowed = await Task.Run(FirewallService.IsPermanentlyAllowed).ConfigureAwait(true);
        _syncing = true; Allowed = allowed; _syncing = false;
    }

    partial void OnAutoRevertMinutesChanged(double value) => Persist();
    partial void OnTransferPortChanged(double value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnDiscoveryPortChanged(double value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnAutoTuneStreamsChanged(bool value) => Persist();
    partial void OnCloseToTrayChanged(bool value) => Persist();
    partial void OnAutoStartOnShellSendChanged(bool value) => Persist();
    partial void OnParallelStreamsChanged(double value) => Persist();
    partial void OnChunkSizeMiBChanged(double value) => Persist();
    partial void OnForceTransferSubnetChanged(bool value) => Persist();

    private void Persist()
    {
        if (_loading) return;
        var s = _store.Current;
        s.Theme = ThemeService.Serialize(SelectedTheme);
        s.DownloadFolder = DownloadFolder;
        s.AutoRevertMinutes = SafeInt(AutoRevertMinutes, s.AutoRevertMinutes);
        s.ReadyAtStart = ReadyAtStart;
        s.TransferPort = SafeInt(TransferPort, s.TransferPort);
        s.DiscoveryPort = SafeInt(DiscoveryPort, s.DiscoveryPort);
        s.AutoTuneStreams = AutoTuneStreams;
        s.CloseToTray = CloseToTray;
        s.AutoStartOnShellSend = AutoStartOnShellSend;
        s.ParallelStreams = SafeInt(ParallelStreams, s.ParallelStreams);
        s.ChunkSizeMiB = SafeInt(ChunkSizeMiB, s.ChunkSizeMiB);
        s.ForceTransferSubnet = ForceTransferSubnet;
        s.PhonesEnabled = PhonesEnabled; s.PhonesPort = SafeInt(PhonesPort, s.PhonesPort); s.PhonesPin = PhonesPin;
        s.QuickShareEnabled = QuickShareEnabled; s.NearbyEnabled = NearbyEnabled; s.BluetoothAtStart = BluetoothIndex switch { 1 => "On", 2 => "Off", _ => "Ask" }; s.QuickSharePort = SafeInt(QuickSharePort, s.QuickSharePort); s.PagePort = SafeInt(PagePort, s.PagePort); s.Notifications = Notifications;
        s.ReceiveFrom = ReceiveFromIndex switch { 0 => "Everyone", 1 => "Trusted", 2 => "Nobody", _ => s.ReceiveFrom };      // -1 while the control loads: must never open up
        s.SortReceived = SortReceived; s.MarkReceived = MarkReceived; s.Hotkey = Hotkey;
        _store.Save();
        _shell.Refresh();
    }

    // ------------------------------------------------------------------------------------ Windows integration

    public async Task LoadIntegrationAsync()
    {
        CanImport = LegacyImport.IsAvailable;
        _syncing = true;
        StartWithWindows = WindowsIntegration.StartWithWindows;
        _syncing = false;
        await LoadAllowedAsync().ConfigureAwait(true);
        if (!WindowsIntegration.IsAvailable)
        {
            MenuStatus = "Only available in the installed version. Run Publish-AirBridge.bat, then the Setup it creates.";
            return;
        }
        try
        {
            string menu = await WindowsIntegration.GetMenuAsync();
            MenuInstalled = menu is "modern" or "classic";
            MenuStatus = menu switch
            {
                "modern" => "Added. On Windows 11 it is in the right-click menu, possibly under \"App extensions\".",
                "classic" => "Added. On Windows 11 it is under \"Show more options\".",
                _ => "Not added.",
            };
            IntegrationReady = true;
        }
        catch (Exception ex) { IntegrationMessage = ex.Message; }
    }

    [RelayCommand] private Task InstallMenuAsync() => ChangeMenuAsync(true);
    [RelayCommand] private Task RemoveMenuAsync() => ChangeMenuAsync(false);

    private async Task ChangeMenuAsync(bool add)
    {
        IntegrationReady = false;                     // disables the buttons while Windows works
        try { IntegrationMessage = await _helper.ChangeMenuAsync(add).ConfigureAwait(true); }
        catch (Exception ex) { IntegrationMessage = ex.Message; }
        await LoadIntegrationAsync().ConfigureAwait(true);
        IntegrationReady = WindowsIntegration.IsAvailable;
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_syncing) return;
        try { WindowsIntegration.StartWithWindows = value; IntegrationMessage = ""; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { IntegrationMessage = "Windows did not allow the change: " + ex.Message; }
    }

    // ------------------------------------------------------------------------------------ data of version 1.0 / 1.1

    [RelayCommand]
    private async Task ImportAsync()
    {
        CanImport = false;
        try
        {
            ImportMessage = await LegacyImport.RunAsync(_helper, _store, _audit).ConfigureAwait(true);
            _loading = true; Load(); _loading = false;
            _theme.Apply(SelectedTheme);
        }
        catch (Exception ex) { ImportMessage = "Nothing was imported: " + ex.Message; CanImport = true; }
    }

    public string BuildReport() => DiagnosticReport.Build(typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "", _store, _audit, _controller);

    private static int SafeInt(double v, int fallback) => double.IsNaN(v) || double.IsInfinity(v) ? fallback : (int)Math.Round(v);
}
