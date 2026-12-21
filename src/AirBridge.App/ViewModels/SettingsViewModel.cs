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
        s.ParallelStreams = SafeInt(ParallelStreams, s.ParallelStreams);
        s.ChunkSizeMiB = SafeInt(ChunkSizeMiB, s.ChunkSizeMiB);
        s.AutoAcceptTrusted = AutoAcceptTrusted;
        s.ForceTransferSubnet = ForceTransferSubnet;
        _store.Save();
        _shell.Refresh();
    }

    private static int SafeInt(double v, int fallback) => double.IsNaN(v) || double.IsInfinity(v) ? fallback : (int)Math.Round(v);
}
