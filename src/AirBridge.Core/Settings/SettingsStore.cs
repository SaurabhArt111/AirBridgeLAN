using System.Text.Json;

namespace AirBridge.Core.Settings;

public sealed class AppSettings
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>"Default" (follow Windows), "Light" or "Dark".</summary>
    public string Theme { get; set; } = "Default";

    public string DownloadFolder { get; set; } = AppPaths.DefaultDownloadDir;

    /// <summary>Minutes of inactivity after which Transfer Mode reverts automatically. 0 = never.</summary>
    public int AutoRevertMinutes { get; set; } = 15;

    public int TransferPort { get; set; } = 45600;
    public int DiscoveryPort { get; set; } = 45601;

    /// <summary>Parallel TCP/TLS data connections per transfer.</summary>
    public int ParallelStreams { get; set; } = 4;

    /// <summary>Pick the number of streams from the link speed of the connection in use (ParallelStreams is then ignored).</summary>
    public bool AutoTuneStreams { get; set; } = true;

    /// <summary>The window's X hides AirBridge in the notification area instead of quitting.</summary>
    public bool CloseToTray { get; set; } = false;

    /// <summary>"Send with AirBridge" in the right-click menu also turns Transfer Mode on.</summary>
    public bool AutoStartOnShellSend { get; set; } = true;

    public int ChunkSizeMiB { get; set; } = 4;

    /// <summary>Skip the accept prompt for devices that were previously marked as trusted.</summary>
    public bool AutoAcceptTrusted { get; set; } = false;

    /// <summary>Always give the adapter the dedicated transfer address, even if it already has a usable one.</summary>
    public bool ForceTransferSubnet { get; set; } = false;

    // ---- phones and other devices with the free LocalSend app

    public bool PhonesEnabled { get; set; } = true;
    public int PhonesPort { get; set; } = 53317;
    /// <summary>Optional: phones must enter this before the accept prompt even appears.</summary>
    public string PhonesPin { get; set; } = "";

    // ---- receiving

    /// <summary>"Everyone" (ask me), "Trusted" (remembered devices only) or "Nobody".</summary>
    public string ReceiveFrom { get; set; } = "Everyone";
    /// <summary>Put single files into Pictures, Videos, Music, Documents, ... below the download folder.</summary>
    public bool SortReceived { get; set; } = false;
    /// <summary>Tag received files as "from another computer", so SmartScreen and Office Protected View check them.</summary>
    public bool MarkReceived { get; set; } = true;

    // ---- sending

    /// <summary>Device that gets files without being chosen first ("" = always choose).</summary>
    public string FavoriteDeviceId { get; set; } = "";
    /// <summary>Ctrl+Alt+B opens the quick panel from anywhere.</summary>
    public bool Hotkey { get; set; } = true;

    public string LastHelperReport { get; set; } = "";

    public void Normalize()
    {
        TransferPort = Math.Clamp(TransferPort, 1024, 65535);
        DiscoveryPort = Math.Clamp(DiscoveryPort, 1024, 65535);
        if (DiscoveryPort == TransferPort) DiscoveryPort = TransferPort == 65535 ? 65534 : TransferPort + 1;
        PhonesPort = Math.Clamp(PhonesPort, 1024, 65535);
        if (PhonesPort == TransferPort || PhonesPort == DiscoveryPort) PhonesPort = 53317;
        PhonesPin = new string((PhonesPin ?? "").Where(char.IsAsciiLetterOrDigit).Take(12).ToArray());
        if (ReceiveFrom is not ("Everyone" or "Trusted" or "Nobody")) ReceiveFrom = "Everyone";
        ParallelStreams = Math.Clamp(ParallelStreams, 1, 16);
        ChunkSizeMiB = Math.Clamp(ChunkSizeMiB, 1, 32);
        AutoRevertMinutes = Math.Clamp(AutoRevertMinutes, 0, 24 * 60);
        if (string.IsNullOrWhiteSpace(DownloadFolder)) DownloadFolder = AppPaths.DefaultDownloadDir;
        if (Theme is not ("Default" or "Light" or "Dark")) Theme = "Default";
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _lock = new();

    public AppSettings Current { get; private set; } = new();
    public event Action? Changed;

    public static SettingsStore Load()
    {
        AppPaths.EnsureUserDir();
        var store = new SettingsStore();
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                store.Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new();
        }
        catch { store.Current = new AppSettings(); }
        store.Current.Normalize();
        store.Save(raiseChanged: false);   // persists the generated DeviceId on first run
        return store;
    }

    public void Save(bool raiseChanged = true)
    {
        lock (_lock)
        {
            Current.Normalize();
            string tmp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Json));
            File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
        }
        if (raiseChanged) Changed?.Invoke();
    }
}
