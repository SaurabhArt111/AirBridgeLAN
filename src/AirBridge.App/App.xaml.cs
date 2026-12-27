using AirBridge.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AirBridge.App;

public partial class App : Application
{
    /// <summary>The main window (used as the owner of native dialogs). It may be hidden while the tray icon keeps the app alive.</summary>
    public static MainWindow? MainWindow { get; private set; }
    public static QuickFlyout? Flyout { get; private set; }
    public static TrayIcon? Tray { get; private set; }
    public static DropWindow? Drop { get; private set; }

    private DispatcherQueueTimer? _inbox;

    public App()
    {
        InitializeComponent();

        // Every way a process can end other than a power cut: make sure Windows is put back first.
        // (A crash or hard kill is covered by the elevated helper, a power cut by recovery at the next start.)
        UnhandledException += (_, _) => AppServices.EmergencyRevert();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => AppServices.EmergencyRevert();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppServices.EmergencyRevert();
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppServices.Initialize(DispatcherQueue.GetForCurrentThread());

        MainWindow = new MainWindow();
        Flyout = new QuickFlyout();
        Drop = new DropWindow();
        CreateTray();
        if (!Program.StartedInTray) MainWindow.Activate();

        // Dirty state from a previous crash / power loss? Restore defaults before the user does anything.
        await AppServices.Controller.RecoverOnStartupAsync(mayAsk: !Program.StartedInTray);
        AppServices.Shell.RefreshAdapters();

        ReadShellInbox();
        _inbox = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _inbox.Interval = TimeSpan.FromMilliseconds(500);
        _inbox.Tick += (_, _) => ReadShellInbox();
        _inbox.Start();
    }

    // ------------------------------------------------------------------------------------ notification area

    private static void CreateTray()
    {
        var shell = AppServices.Shell;
        Tray = new TrayIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AirBridge.ico"));
        Tray.LeftClick += () => Flyout!.Toggle();
        Tray.HotkeyPressed += () => Flyout!.Toggle();
        Tray.SessionEnding += AppServices.EmergencyRevert;
        Tray.SetHotkey(AppServices.Settings.Current.Hotkey);
        Tray.MenuRequested += () => Tray.ShowMenu(new (string, Action)?[]
        {
            ("Open AirBridge LAN", () => MainWindow!.ShowFromTray()),
            ("Received files", () => MainWindow!.ShowFromTray("received")),
            (Drop!.IsOpen ? "Hide drop window" : "Show drop window", () => Drop!.Toggle()),
            null,
            shell.CanRevert ? ("Stop && Revert to Default", () => shell.StopAndRevertCommand.Execute(null))
                            : ("Start Transfer Mode", () => shell.ActivateCommand.Execute(null)),
            null,
            ("Quit", () => MainWindow!.Quit()),
        });
        void Tip() => Tray!.SetTooltip("AirBridge LAN - " + shell.StatusText);
        shell.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(shell.StatusText)) Tip(); };
        Tip();

        // Say when something finished, but only if AirBridge is not on screen anyway.
        AppServices.Transfer.JobAdded += job =>
        {
            int told = 0;
            job.Updated += j =>
            {
                if (!j.IsFinished) { Interlocked.Exchange(ref told, 0); return; }        // a failed send can be tried again
                if (Interlocked.Exchange(ref told, 1) == 1 || j.Status is TransferStatus.Cancelled or TransferStatus.Declined) return;
                AppServices.Ui.Post(() =>
                {
                    if (MainWindow!.IsShown || Flyout!.IsOpen) return;
                    bool ok = j.Status == TransferStatus.Completed;
                    string who = j.Direction == TransferDirection.Send ? $"sent to {j.PeerName}" : $"received from {j.PeerName}";
                    Tray!.Notify(ok ? "Transfer complete" : "Transfer failed", ok ? $"{j.Title} {who}" : j.Error ?? j.Title);
                });
            };
        };
    }

    // ------------------------------------------------------------------------------------ "Send with AirBridge"

    private static void ReadShellInbox()
    {
        try { if (Program.TakeShowRequest()) MainWindow!.ShowFromTray(); } catch (IOException) { }
        var paths = new List<string>();
        foreach (var inbox in Program.ShellInboxes())
        {
            try
            {
                if (!Directory.Exists(inbox)) continue;
                foreach (var file in Directory.GetFiles(inbox, "*.txt"))
                {
                    paths.AddRange(File.ReadAllLines(file));
                    File.Delete(file);
                }
            }
            catch (IOException) { }                      // still locked: retry on the next tick
            catch (UnauthorizedAccessException) { }
        }
        if (paths.Count == 0) return;

        // No auto-send, not even to the favorite: the person always picks the device for items that came from Explorer.
        AppServices.Hub.SetPending(AppServices.Hub.PendingPaths.Concat(paths).Distinct().ToList(), autoSend: false);
        if (!AppServices.Hub.HasPending) return;
        Flyout!.Show();
        if (AppServices.Settings.Current.AutoStartOnShellSend && AppServices.Shell.ActivateCommand.CanExecute(null))
            AppServices.Shell.ActivateCommand.Execute(null);
    }
}
