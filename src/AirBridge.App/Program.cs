using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AirBridge.App;

/// <summary>
/// Custom entry point (XAML's generated Main is disabled via DISABLE_XAML_GENERATED_MAIN) so that the very same exe can
/// run in two roles:
///   AirBridge.exe                      normal UI
///   AirBridge.exe --watchdog &lt;pid&gt;     headless helper that reverts network changes if &lt;pid&gt; dies unexpectedly
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == Watchdog.Arg && int.TryParse(args[1], out int pid))
            return Watchdog.RunAsync(pid).GetAwaiter().GetResult();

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
