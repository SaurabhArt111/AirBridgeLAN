using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AirBridge.App;

/// <summary>
/// Custom entry point (XAML's generated Main is disabled via DISABLE_XAML_GENERATED_MAIN) so that the very same exe can
/// run in several roles:
///   AirBridge.exe                      normal UI
///   AirBridge.exe --tray               start hidden in the notification area (start with Windows, right-click menu)
///   AirBridge.exe &lt;paths...&gt;           pre-select these files for sending
///   AirBridge.exe --watchdog &lt;pid&gt;     headless helper that reverts network changes if &lt;pid&gt; dies unexpectedly
/// </summary>
public static class Program
{
    public const string TrayArg = "--tray";

    /// <summary>Paths picked in Explorer arrive here as "*.txt" files (UTF-8, one path per line).</summary>
    public static string ShellInbox => Path.Combine(LocalAppData, "AirBridge", "inbox");

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>True when this run started hidden: the window's X then hides it again instead of quitting.</summary>
    public static bool StartedInTray { get; private set; }

    /// <summary>
    /// The inbox, plus the private copy of AppData that Windows may give the Windows 11 menu component because it has a package identity.
    /// </summary>
    public static IEnumerable<string> ShellInboxes()
    {
        yield return ShellInbox;
        string packages = Path.Combine(LocalAppData, "Packages");
        if (!Directory.Exists(packages)) yield break;
        foreach (var p in Directory.GetDirectories(packages, "AirBridgeLAN.ShellMenu_*"))
            yield return Path.Combine(p, "LocalCache", "Local", "AirBridge", "inbox");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == Watchdog.Arg && int.TryParse(args[1], out int pid))
            return Watchdog.RunAsync(pid).GetAwaiter().GetResult();

        StartedInTray = args.Contains(TrayArg);

        // Paths on the command line are queued on disk; the running (or this new) instance picks them up.
        var shared = args.Where(a => File.Exists(a) || Directory.Exists(a)).Select(Path.GetFullPath).ToArray();
        if (shared.Length > 0)
        {
            Directory.CreateDirectory(ShellInbox);
            string name = Path.Combine(ShellInbox, Guid.NewGuid().ToString());
            File.WriteAllLines(name + ".tmp", shared);
            File.Move(name + ".tmp", name + ".txt");       // never visible half-written
        }

        // One instance only: two instances would fight over the same adapter and recovery file.
        using var single = new Mutex(true, @"Global\AirBridgeLAN.SingleInstance", out bool isFirst);
        if (!isFirst) return 0;

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            var app = new App();   // keeps itself alive through Application.Current
        });
        return 0;
    }
}
