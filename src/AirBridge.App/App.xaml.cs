using AirBridge.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AirBridge.App;

public partial class App : Application
{
    /// <summary>The main window (used as the owner of native dialogs). It may be hidden while the tray icon keeps the app alive.</summary>
    public static MainWindow? MainWindow { get; private set; }
    /// <summary>The quick panel; built when it is needed for the first time.</summary>
    public static QuickFlyout Flyout => _flyout ??= new QuickFlyout();
    private static QuickFlyout? _flyout;
    public static bool IsFlyoutOpen => _flyout is { IsOpen: true };
    public static TrayIcon? Tray { get; private set; }
    public static DropWindow Drop => _drop ??= new DropWindow();
    private static DropWindow? _drop;

    private readonly List<FileSystemWatcher> _inbox = new();
    private Timer? _rescan;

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
        CreateTray();
        Notifications.Start();
        PowerSaver.Start();
        if (!Program.StartedInTray) MainWindow.Activate();

        // Dirty state from a previous crash / power loss? Restore defaults before the user does anything.
        await AppServices.Controller.RecoverOnStartupAsync(mayAsk: !Program.StartedInTray);
        AppServices.Shell.RefreshAdapters();

        // Ready like any other sharing app: only if Setup allowed AirBridge in the firewall, so nothing is changed and nobody is asked.
        if (AppServices.Settings.Current.ReadyAtStart) await AppServices.Controller.ActivateQuietlyAsync();

        WatchShellInbox();
        // Starting hidden: hand back what only start-up needed.
        PowerSaver.Update();
    }

    /// <summary>Closes the helper windows and removes the tray icon at the end of the process.</summary>
    public static void DisposeWindows()
    {
        Notifications.Stop();
        Tray?.Dispose(); _flyout?.Dispose(); _drop?.Dispose();
    }

    // ------------------------------------------------------------------------------------ notification area

    private static void CreateTray()
    {
        var shell = AppServices.Shell;
        Tray = new TrayIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AirBridge.ico"));
        Tray.LeftClick += () => Flyout.Toggle();
        Tray.HotkeyPressed += () => Flyout.Toggle();
        Tray.SessionEnding += AppServices.EmergencyRevert;
        Tray.SetHotkey(AppServices.Settings.Current.Hotkey);
        Tray.MenuRequested += () => Tray.ShowMenu(new (string, Action)?[]
        {
            ("Open AirBridge LAN", () => MainWindow!.ShowFromTray()),
            ("Received files", () => MainWindow!.ShowFromTray("received")),
            (_drop is { IsOpen: true } ? "Hide drop window" : "Show drop window", () => Drop.Toggle()),
            ("Connect an iPhone or any phone…", () => _ = QrDialog.ShowAsync()),
            null,
            shell.CanRevert ? (shell.IsLight ? "Turn Transfer Mode off" : "Stop && Revert to Default", () => shell.StopAndRevertCommand.Execute(null))
                            : ("Start Transfer Mode", () => shell.ActivateCommand.Execute(null)),
            null,
            ("Quit", () => MainWindow!.Quit()),
        });
        void Tip() => Tray!.SetTooltip("AirBridge LAN - " + shell.StatusText);
        shell.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(shell.StatusText)) Tip(); };
        Tip();
    }

    // ------------------------------------------------------------------------------------ "Send with AirBridge"

    /// <summary>
    /// Windows reports new files; nothing has to look twice a second. The slow second look is for the menu's private folder, which may not
    /// exist yet, and for reports that Windows dropped.
    /// </summary>
    private void WatchShellInbox()
    {
        ReadShellInbox();
        foreach (var inbox in Program.ShellInboxes())
        {
            try
            {
                Directory.CreateDirectory(inbox);
                var w = new FileSystemWatcher(inbox) { NotifyFilter = NotifyFilters.FileName };
                w.Created += (_, _) => AppServices.Ui.Post(ReadShellInbox);
                w.Renamed += (_, _) => AppServices.Ui.Post(ReadShellInbox);
                w.EnableRaisingEvents = true;
                _inbox.Add(w);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        _rescan = new Timer(_ => AppServices.Ui.Post(ReadShellInbox), null, 4000, 4000);
    }

    private static void ReadShellInbox()
    {
        try { if (Program.TakeShowRequest()) MainWindow!.ShowFromTray(); } catch (IOException) { }
        var paths = new List<string>();
        string? text = null, device = null;
        foreach (var inbox in Program.ShellInboxes())
        {
            try
            {
                if (!Directory.Exists(inbox)) continue;
                foreach (var file in Directory.GetFiles(inbox, "*.txt"))
                {
                    foreach (string line in File.ReadAllLines(file))
                        if (line.StartsWith("to|", StringComparison.Ordinal)) device = line[3..]; else paths.Add(ShareTarget.Resolve(inbox, line));
                    File.Delete(file);
                }
                foreach (var file in Directory.GetFiles(inbox, "*" + ShareTarget.TextExtension))
                {
                    text = File.ReadAllText(file);
                    File.Delete(file);
                }
            }
            catch (IOException) { }                      // still locked: retry on the next tick
            catch (UnauthorizedAccessException) { }
        }
        if (paths.Count == 0 && string.IsNullOrWhiteSpace(text)) return;

        // Sent only if the person picked a device in the right-click menu; otherwise the choice is made here, whatever the default device is.
        if (paths.Count == 0) AppServices.Hub.SetPendingText(text!);
        else AppServices.Hub.SetPending(AppServices.Hub.PendingPaths.Concat(paths).Distinct().ToList(), autoSend: false);
        if (!AppServices.Hub.HasPending) return;
        Flyout.Show();
        if (AppServices.Settings.Current.AutoStartOnShellSend && AppServices.Shell.ActivateCommand.CanExecute(null))
            AppServices.Shell.ActivateCommand.Execute(null);
        if (device is { Length: > 0 } && paths.Count > 0) AppServices.Hub.SendPendingWhenHere(device);
    }
}
