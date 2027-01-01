using AirBridge.App.ViewModels;
using Microsoft.UI.Dispatching;

namespace AirBridge.App.Services;

/// <summary>Composition root: builds Core services and view models once, in dependency order.</summary>
public static class AppServices
{
    public static IUiDispatcher Ui { get; private set; } = null!;
    public static SettingsStore Settings { get; private set; } = null!;
    public static AuditDatabase Audit { get; private set; } = null!;
    public static DeviceCertificate Certificate { get; private set; } = null!;
    public static DeviceIdentity Self { get; private set; } = null!;
    public static HelperClient Network { get; private set; } = null!;
    public static PeerDiscoveryService Discovery { get; private set; } = null!;
    public static FileTransferService Transfer { get; private set; } = null!;
    public static LocalSendService Phones { get; private set; } = null!;
    public static QuickShareService QuickShare { get; private set; } = null!;
    public static WebPageService Page { get; private set; } = null!;
    public static NearbyRadio Radio { get; private set; } = null!;
    public static TransferModeController Controller { get; private set; } = null!;
    public static ThemeService Theme { get; private set; } = null!;

    public static ShellViewModel Shell { get; private set; } = null!;
    public static TransferHubViewModel Hub { get; private set; } = null!;
    public static ActiveTransfersViewModel Transfers { get; private set; } = null!;
    public static AuditLogViewModel AuditLog { get; private set; } = null!;
    public static ReceivedFilesViewModel Received { get; private set; } = null!;
    public static SettingsViewModel SettingsVm { get; private set; } = null!;

    public static void Initialize(DispatcherQueue dispatcher)
    {
        AppPaths.EnsureUserDir();
        Outbox.Clean(Program.ShellInboxes().Select(i => Path.Combine(Path.GetDirectoryName(i)!, "outbox")));
        Ui = new DispatcherQueueUi(dispatcher);
        Settings = SettingsStore.Load();

        Audit = new AuditDatabase();
        Audit.Initialize();

        Self = DeviceIdentity.Create(Settings.Current.DeviceId);
        Certificate = DeviceCertificate.LoadOrCreate(Self.Name);

        Network = new HelperClient(Audit);
        Discovery = new PeerDiscoveryService(Self, Audit);
        Transfer = new FileTransferService(Settings, Audit, Certificate, Self);
        Phones = new LocalSendService(Settings, Audit, Certificate, Self, Transfer);
        QuickShare = new QuickShareService(Settings, Audit, Self, Transfer);
        QuickShare.UseRadio(Radio = new NearbyRadio());
        Page = new WebPageService(Settings, Audit, Self, Transfer);
        Controller = new TransferModeController(Network, Discovery, Transfer, Phones, QuickShare, Page, Settings, Audit, Certificate, Self);
        Theme = new ThemeService();

        Shell = new ShellViewModel(Controller, Settings, Ui);
        Hub = new TransferHubViewModel(Shell, Discovery, Phones, QuickShare, Page, Transfer, Settings, Ui);
        Transfers = new ActiveTransfersViewModel(Transfer, Ui);
        AuditLog = new AuditLogViewModel(Audit, Shell, Ui);
        Received = new ReceivedFilesViewModel(Settings, Ui);
        SettingsVm = new SettingsViewModel(Settings, Theme, Shell, Network, Audit, Controller);

        Audit.Log(AuditCategory.App, "AppStarted", $"AirBridge LAN started on {Self.Name} ({Self.Os}).");
    }

    /// <summary>Last-chance, synchronous revert for crash/exit hooks. Never throws.</summary>
    public static void EmergencyRevert()
    {
        try { Controller?.ShutdownAsync().Wait(TimeSpan.FromSeconds(10)); } catch { }
    }
}
