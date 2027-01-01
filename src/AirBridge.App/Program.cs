using System.Runtime.CompilerServices;
using AirBridge.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AirBridge.App;

/// <summary>
/// Custom entry point (XAML's generated Main is disabled via DISABLE_XAML_GENERATED_MAIN) so that the very same exe can
/// run in several roles:
///   AirBridge.exe                            normal UI, with the user's normal rights
///   AirBridge.exe --tray                     start hidden in the notification area (start with Windows, right-click menu)
///   AirBridge.exe &lt;paths...&gt;                 pre-select these files for sending
///   AirBridge.exe --autostart on|off         used by Setup, runs as the person who started it
///   AirBridge.exe --firewall add|remove      used by Setup and uninstall, which already have administrator rights
///   AirBridge.exe --helper &lt;pipe&gt; &lt;pid&gt;      elevated, no window: changes and restores the network settings for the app &lt;pid&gt;
/// </summary>
public static class Program
{
    public const string TrayArg = "--tray";
    private const string ShowRequest = "show.request";
    public const string InstanceName = @"Global\AirBridgeLAN.SingleInstance";

    /// <summary>Paths picked in Explorer or in the Share window arrive here as "*.txt" files (UTF-8, one path per line), shared text as "*.say".</summary>
    public static string ShellInbox => Path.Combine(AppPaths.UserDir, "inbox");

    /// <summary>True when this run started hidden: the window's X then hides it again instead of quitting.</summary>
    public static bool StartedInTray { get; private set; }

    /// <summary>
    /// The inbox, plus the private copy of AppData that Windows may give the Windows 11 menu component because it has a package identity.
    /// </summary>
    public static IEnumerable<string> ShellInboxes()
    {
        yield return ShellInbox;
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (!Directory.Exists(packages)) yield break;
        foreach (var p in Directory.GetDirectories(packages, "AirBridgeLAN.ShellMenu_*"))
            yield return Path.Combine(p, "LocalCache", "Local", "AirBridge", "inbox");
    }

    /// <summary>AirBridge was started a second time: the person wants to see the window.</summary>
    public static bool TakeShowRequest()
    {
        string f = Path.Combine(ShellInbox, ShowRequest);
        if (!File.Exists(f)) return false;
        File.Delete(f);
        return true;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        // The helper must stay small: decide before anything of the user interface is loaded.
        if (HelperServer.TryParseArgs(args, out string pipe, out int appPid))
            return HelperHost.RunAsync(pipe, appPid, (audit, store) => new NetworkStateManager(audit, new FirewallService(), store), WindowsIntegration.ChangeMenuAsAdminAsync).GetAwaiter().GetResult();
        if (args is ["--autostart", var value]) { WindowsIntegration.StartWithWindows = value == "on"; return 0; }

        if (args is ["--firewall", var change])
        {
            try { new FirewallService().SetPermanent(change == "add"); return 0; }
            catch (Exception) { return 1; }                 // Settings shows the state and offers it again
        }

        if (ShareTarget.TryHandle()) return 0;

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
        Mutex single;
        bool isFirst;
        try { single = new Mutex(true, InstanceName, out isFirst); }
        catch (UnauthorizedAccessException) { return 0; }           // running for another Windows user, or a 1.x version still open
        using (single)
        {
            if (!isFirst)
            {
                if (shared.Length == 0 && !StartedInTray) { Directory.CreateDirectory(ShellInbox); File.WriteAllText(Path.Combine(ShellInbox, ShowRequest), ""); }
                return 0;
            }
            RunUi();
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunUi()
    {
        Win32.SetAppId("AirBridgeLAN.App");              // same id as the Start menu shortcut: right name and icon on the taskbar
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            var app = new App();   // keeps itself alive through Application.Current
        });
    }
}
