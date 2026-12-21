using AirBridge.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AirBridge.App;

public partial class App : Application
{
    /// <summary>The single main window (used as the owner of native dialogs).</summary>
    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();

        // Every way a process can end other than a power cut: make sure Windows is put back first.
        // (A power cut / hard kill is covered by the watchdog process and by start-up recovery.)
        UnhandledException += (_, _) => AppServices.EmergencyRevert();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => AppServices.EmergencyRevert();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppServices.EmergencyRevert();
        Microsoft.Win32.SystemEvents.SessionEnding += (_, _) => AppServices.EmergencyRevert();   // log-off / shutdown
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppServices.Initialize(DispatcherQueue.GetForCurrentThread());

        MainWindow = new MainWindow();
        MainWindow.Activate();

        // Dirty state from a previous crash / power loss? Restore defaults before the user does anything.
        await AppServices.Controller.RecoverOnStartupAsync();
        AppServices.Shell.RefreshAdapters();
    }
}
