using System.Text.Json;

namespace AirBridge.Core.Settings;

public sealed class AppSettings
{
    /// <summary>Which defaults the file was written with; see <see cref="Upgrade"/>.</summary>
    public int Version { get; set; }

    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>"Default" (follow Windows), "Light" or "Dark".</summary>
    public string Theme { get; set; } = "Default";

    public string DownloadFolder { get; set; } = AppPaths.DefaultDownloadDir;

    /// <summary>Minutes of inactivity after which Transfer Mode reverts automatically. 0 = never.</summary>
    public int AutoRevertMinutes { get; set; } = 60;

    public int TransferPort { get; set; } = 45600;
    public int DiscoveryPort { get; set; } = 45601;

    /// <summary>Parallel TCP/TLS data connections per transfer.</summary>
    public int ParallelStreams { get; set; } = 4;

    /// <summary>Pick the number of streams from the link speed of the connection in use (ParallelStreams is then ignored).</summary>
    public bool AutoTuneStreams { get; set; } = true;

    /// <summary>The window's X hides AirBridge in the notification area instead of quitting.</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>The "AirBridge keeps running here" hint was shown.</summary>
    public bool TrayHintShown { get; set; }

    /// <summary>Turn Transfer Mode on when AirBridge starts, if that is possible without an administrator prompt.</summary>
    public bool ReadyAtStart { get; set; } = true;

    /// <summary>Windows notification at the end of a transfer.</summary>
    public bool Notifications { get; set; } = true;

    /// <summary>"Send with AirBridge" in the right-click menu also turns Transfer Mode on.</summary>
    public bool AutoStartOnShellSend { get; set; } = true;

    public int ChunkSizeMiB { get; set; } = 4;

    /// <summary>Always give the adapter the dedicated transfer address, even if it already has a usable one.</summary>
    public bool ForceTransferSubnet { get; set; } = false;

    // ---- phones and other devices with the free LocalSend app

    public bool PhonesEnabled { get; set; } = true;
    public int PhonesPort { get; set; } = 53317;
    /// <summary>Optional: phones must enter this before the accept prompt even appears.</summary>
    public string PhonesPin { get; set; } = "";

    // ---- Android's built-in Quick Share, and the page for phones without any app

    public bool QuickShareEnabled { get; set; } = true;
    public int QuickSharePort { get; set; } = 45610;
    /// <summary>Quick Share over Bluetooth and a direct Wi-Fi link, for phones that are not in the same network.</summary>
    public bool NearbyEnabled { get; set; } = true;
    /// <summary>"Ask", "On" or "Off": what to do when Transfer Mode starts and Bluetooth is off.</summary>
    public string BluetoothAtStart { get; set; } = "Ask";
    /// <summary>AirBridge turned Bluetooth on and has to turn it off again, also after a crash.</summary>
    public bool BluetoothIsOurs { get; set; }
    public int PagePort { get; set; } = 45612;

    // ---- receiving

    /// <summary>"Everyone" (ask me), "Trusted" (remembered devices only) or "Nobody".</summary>
    public string ReceiveFrom { get; set; } = "Everyone";
    /// <summary>Put single files into Pictures, Videos, Music, Documents, ... below the download folder.</summary>
    public bool SortReceived { get; set; } = false;
    /// <summary>Tag received files as "from another computer", so SmartScreen and Office Protected View check them.</summary>
    public bool MarkReceived { get; set; } = true;

    // ---- sending

    /// <summary>The devices on the inner disc of the Transfer Hub, at most five. They stay there while they are away.</summary>
    public List<FavoriteDevice> Favorites { get; set; } = new();
    /// <summary>Device that gets files without being chosen first ("" = always choose).</summary>
    public string FavoriteDeviceId { get; set; } = "";
    /// <summary>Ctrl+Alt+B opens the quick panel from anywhere.</summary>
    public bool Hotkey { get; set; } = true;

    public string LastHelperReport { get; set; } = "";

    /// <summary>1.3 closes to the notification area unless the person decides otherwise from then on.</summary>
    internal void Upgrade()
    {
        if (Version < 3) CloseToTray = true;
        if (Version < 4 && AutoRevertMinutes == 15) AutoRevertMinutes = 60;       // 15 minutes ended transfers that were still being prepared
        Version = 4;
    }

    public void Normalize()
    {
        TransferPort = Math.Clamp(TransferPort, 1024, 65535);
        DiscoveryPort = Math.Clamp(DiscoveryPort, 1024, 65535);
        if (DiscoveryPort == TransferPort) DiscoveryPort = TransferPort == 65535 ? 65534 : TransferPort + 1;
        PhonesPort = Math.Clamp(PhonesPort, 1024, 65535);
        if (PhonesPort == TransferPort || PhonesPort == DiscoveryPort) PhonesPort = 53317;
        QuickSharePort = Math.Clamp(QuickSharePort, 1024, 65535);
        PagePort = Math.Clamp(PagePort, 1024, 65535);
        // Every service needs a port of its own.
        var taken = new HashSet<int> { TransferPort, DiscoveryPort, PhonesPort };
        while (!taken.Add(QuickSharePort)) QuickSharePort = QuickSharePort == 65535 ? 45610 : QuickSharePort + 1;
        while (!taken.Add(PagePort)) PagePort = PagePort == 65535 ? 45612 : PagePort + 1;
        PhonesPin = new string((PhonesPin ?? "").Where(char.IsAsciiLetterOrDigit).Take(12).ToArray());
        if (BluetoothAtStart is not ("Ask" or "On" or "Off")) BluetoothAtStart = "Ask";
        Favorites = (Favorites ?? new()).Where(f => f != null && !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrEmpty(f.Id)).Take(FavoriteDevice.Max).ToList();
        if (ReceiveFrom is not ("Everyone" or "Trusted" or "Nobody")) ReceiveFrom = "Everyone";
        ParallelStreams = Math.Clamp(ParallelStreams, 1, 16);
        ChunkSizeMiB = Math.Clamp(ChunkSizeMiB, 1, 32);
        AutoRevertMinutes = Math.Clamp(AutoRevertMinutes, 0, 24 * 60);
        if (string.IsNullOrWhiteSpace(DownloadFolder)) DownloadFolder = AppPaths.DefaultDownloadDir;
        if (Theme is not ("Default" or "Light" or "Dark")) Theme = "Default";
    }
}

/// <summary>Enough to show a favorite while it is away, and to recognise it when it is back.</summary>
public sealed class FavoriteDevice
{
    public const int Max = 5;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public PeerKind Kind { get; set; }
    public string DeviceType { get; set; } = "";

    /// <summary>Quick Share devices have no lasting identity, only a name.</summary>
    public bool Is(Peer p) => Kind == p.Kind && (Kind == PeerKind.QuickShare ? Name == p.Name : Id == p.DeviceId);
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
        store.Current.Upgrade();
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
