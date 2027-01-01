using System.Runtime.InteropServices;

namespace AirBridge.App.Services;

/// <summary>
/// AirBridge spends most of its life hidden. Then nothing on screen has to be kept up to date, Windows may run it on the efficient cores at low
/// clock speed (what Task Manager calls efficiency mode), and memory that only the window needed goes back to Windows. A running transfer
/// always gets full speed.
/// </summary>
public static class PowerSaver
{
    [StructLayout(LayoutKind.Sequential)] private struct Throttling { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int what, ref Throttling info, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr process);

    private static Timer? _later;
    private static bool? _saving;

    /// <summary>Somebody can see the window or the quick panel.</summary>
    public static bool IsVisible => App.MainWindow is { IsShown: true } || App.IsFlyoutOpen;

    public static void Start()
    {
        AppServices.Transfer.JobAdded += job =>
        {
            bool active = job.IsActive;
            job.Updated += j => { if (j.IsActive != active) { active = j.IsActive; AppServices.Ui.Post(Update); } };
            AppServices.Ui.Post(Update);
        };
        Update();
    }

    /// <summary>Call on the UI thread whenever a window appears or disappears, or a transfer starts or ends.</summary>
    public static void Update()
    {
        bool visible = IsVisible, saving = !visible && AppServices.Transfer.ActiveJobCount == 0;
        AppServices.Shell.IsWatched = visible;
        AppServices.Discovery.Quiet = AppServices.Phones.Quiet = !visible;
        NearbyBeacon.Update(visible && AppServices.Shell.IsActive && AppServices.Settings.Current.QuickShareEnabled);
        AppServices.QuickShare.Listen(visible && AppServices.Transfer.ActiveJobCount == 0);        // searching would take air time from the transfer
        BluetoothSwitch.Update();
        if (saving == _saving) return;
        _saving = saving;
        Throttle(saving);
        _later?.Dispose();
        _later = saving ? new Timer(_ => Trim(), null, 8000, Timeout.Infinite) : null;
    }

    private static void Throttle(bool on)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) return;
        // Mask 1 = execution speed. ControlMask 0 hands the decision back to Windows.
        var info = new Throttling { Version = 1, ControlMask = on ? 1u : 0u, StateMask = on ? 1u : 0u };
        SetProcessInformation(GetCurrentProcess(), 4 /* ProcessPowerThrottling */, ref info, Marshal.SizeOf<Throttling>());
    }

    private static void Trim()
    {
        if (_saving != true) return;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        EmptyWorkingSet(GetCurrentProcess());
    }
}
