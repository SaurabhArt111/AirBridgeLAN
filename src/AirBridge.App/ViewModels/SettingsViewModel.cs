using AirBridge.App.Services;
using Microsoft.UI.Xaml;

namespace AirBridge.App.ViewModels;

/// <summary>Settings page. Every change is saved immediately (no Save button); the theme change is applied live.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly ThemeService _theme;
    private readonly ShellViewModel _shell;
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
    [ObservableProperty] private bool _integrationReady;
    [ObservableProperty] private string _integrationMessage = "";
    private bool _syncing;

    [ObservableProperty] private double _parallelStreams;
    [ObservableProperty] private double _chunkSizeMiB;
    [ObservableProperty] private bool _autoAcceptTrusted;
    [ObservableProperty] private bool _forceTransferSubnet;
    [ObservableProperty] private bool _showRestartHint;

    public ElementTheme SelectedTheme => ThemeIndex switch { 1 => ElementTheme.Light, 2 => ElementTheme.Dark, _ => ElementTheme.Default };

    public SettingsViewModel(SettingsStore store, ThemeService theme, ShellViewModel shell)
    {
        _store = store; _theme = theme; _shell = shell;
        Load();
        _loading = false;
    }

    private void Load()
    {
        var s = _store.Current;
        ThemeIndex = s.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        DownloadFolder = s.DownloadFolder;
        AutoRevertMinutes = s.AutoRevertMinutes;
        TransferPort = s.TransferPort;
        DiscoveryPort = s.DiscoveryPort;
        ParallelStreams = s.ParallelStreams;
        AutoTuneStreams = s.AutoTuneStreams;
        CloseToTray = s.CloseToTray;
        AutoStartOnShellSend = s.AutoStartOnShellSend;
        ChunkSizeMiB = s.ChunkSizeMiB;
        AutoAcceptTrusted = s.AutoAcceptTrusted;
        ForceTransferSubnet = s.ForceTransferSubnet;
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_loading) return;
        _theme.Apply(SelectedTheme);              // live switch - no restart
        Persist();
    }

    partial void OnDownloadFolderChanged(string value) => Persist();
    partial void OnAutoRevertMinutesChanged(double value) => Persist();
    partial void OnTransferPortChanged(double value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnDiscoveryPortChanged(double value) { ShowRestartHint = _shell.IsActive; Persist(); }
    partial void OnAutoTuneStreamsChanged(bool value) => Persist();
    partial void OnCloseToTrayChanged(bool value) => Persist();
    partial void OnAutoStartOnShellSendChanged(bool value) => Persist();
    partial void OnParallelStreamsChanged(double value) => Persist();
    partial void OnChunkSizeMiBChanged(double value) => Persist();
    partial void OnAutoAcceptTrustedChanged(bool value) => Persist();
    partial void OnForceTransferSubnetChanged(bool value) => Persist();

    private void Persist()
    {
        if (_loading) return;
        var s = _store.Current;
        s.Theme = ThemeService.Serialize(SelectedTheme);
        s.DownloadFolder = DownloadFolder;
        s.AutoRevertMinutes = SafeInt(AutoRevertMinutes, s.AutoRevertMinutes);
        s.TransferPort = SafeInt(TransferPort, s.TransferPort);
        s.DiscoveryPort = SafeInt(DiscoveryPort, s.DiscoveryPort);
        s.AutoTuneStreams = AutoTuneStreams;
        s.CloseToTray = CloseToTray;
        s.AutoStartOnShellSend = AutoStartOnShellSend;
        s.ParallelStreams = SafeInt(ParallelStreams, s.ParallelStreams);
        s.ChunkSizeMiB = SafeInt(ChunkSizeMiB, s.ChunkSizeMiB);
        s.AutoAcceptTrusted = AutoAcceptTrusted;
        s.ForceTransferSubnet = ForceTransferSubnet;
        _store.Save();
        _shell.Refresh();
    }

    // ------------------------------------------------------------------------------------ Windows integration

    public Task LoadIntegrationAsync() => RunIntegrationAsync("Status");

    [RelayCommand] private Task InstallMenuAsync() => RunIntegrationAsync("InstallMenu");
    [RelayCommand] private Task RemoveMenuAsync() => RunIntegrationAsync("RemoveMenu");

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (!_syncing) _ = RunIntegrationAsync(value ? "EnableAutoStart" : "DisableAutoStart");
    }

    private async Task RunIntegrationAsync(string action)
    {
        if (!WindowsIntegration.IsAvailable)
        {
            MenuStatus = "Only available in the installed version. Run Publish-AirBridge.bat, then the Setup it creates.";
            return;
        }
        IntegrationReady = false;                     // disables the controls while Windows works
        _syncing = true;
        try
        {
            var r = await WindowsIntegration.RunAsync(action);
            if (action == "Status" || r.Menu.Length > 0)
            {
                MenuInstalled = r.Menu is "modern" or "classic";
                MenuStatus = r.Menu switch
                {
                    "modern" => "Added. On Windows 11 it is in the right-click menu, possibly under \"App extensions\".",
                    "classic" => "Added. On Windows 11 it is under \"Show more options\".",
                    _ => "Not added.",
                };
                StartWithWindows = r.AutoStart;
            }
            else if (action.EndsWith("AutoStart", StringComparison.Ordinal)) StartWithWindows = action != "EnableAutoStart";     // it failed: flip back
            IntegrationMessage = r.Message;
        }
        catch (Exception ex) { IntegrationMessage = ex.Message; }
        finally { _syncing = false; IntegrationReady = true; }
    }

    private static int SafeInt(double v, int fallback) => double.IsNaN(v) || double.IsInfinity(v) ? fallback : (int)Math.Round(v);
}
