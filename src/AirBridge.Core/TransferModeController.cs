using System.Diagnostics;

namespace AirBridge.Core;

/// <summary>
/// Orchestrates "Transfer Mode": network apply → TLS listener → discovery → watchdog, and the exact reverse on stop.
/// Any failure while activating rolls everything back, so the PC never stays half-configured.
/// </summary>
public sealed class TransferModeController
{
    private readonly NetworkStateManager _net;
    private readonly PeerDiscoveryService _discovery;
    private readonly FileTransferService _transfer;
    private readonly SettingsStore _settings;
    private readonly AuditDatabase _audit;
    private readonly DeviceCertificate _cert;
    private readonly DeviceIdentity _self;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _watchdog;
    private Timer? _idleTimer;

    public TransferModeState State => _net.State;
    public ActivationResult? Active { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? AutoRevertDeadlineUtc { get; private set; }
    /// <summary>Set when start-up found (and repaired) a dirty state from a crash or power loss.</summary>
    public bool RecoveredOnStartup { get; private set; }

    public event Action? Changed;

    public TransferModeController(NetworkStateManager net, PeerDiscoveryService discovery, FileTransferService transfer,
        SettingsStore settings, AuditDatabase audit, DeviceCertificate cert, DeviceIdentity self)
    {
        _net = net; _discovery = discovery; _transfer = transfer; _settings = settings; _audit = audit; _cert = cert; _self = self;
        _net.StateChanged += _ => Changed?.Invoke();
    }

    public IReadOnlyList<AdapterCandidate> DetectAdapters() => _net.DetectCandidates();
    public RecoveryState? RecoveryState => _net.Current;

    // ------------------------------------------------------------------------------------ start-up recovery

    public async Task RecoverOnStartupAsync()
    {
        try { RecoveredOnStartup = await _net.RecoverIfDirtyAsync().ConfigureAwait(false); }
        catch (Exception ex) { LastError = "Automatic recovery failed: " + ex.Message; }
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------------------------ activate

    public async Task<bool> ActivateAsync(string? adapterId = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State == TransferModeState.Active) return true;
            LastError = null;
            var s = _settings.Current;
            try
            {
                Active = await _net.ActivateAsync(new NetworkActivationOptions
                {
                    PreferredAdapterId = adapterId, TransferPort = s.TransferPort, DiscoveryPort = s.DiscoveryPort,
                    ForceTransferSubnet = s.ForceTransferSubnet, DeviceSeed = _self.Id,
                }).ConfigureAwait(false);

                _watchdog = TryLaunchWatchdog();          // a second process that reverts even if we are killed
                _transfer.StartListening();
                _discovery.Start(s.DiscoveryPort, s.TransferPort, _cert.Fingerprint, Active.AdapterId);

                _transfer.TouchActivity();
                StartIdleTimer();
                _audit.Log(AuditCategory.System, "TransferModeStarted",
                    $"Transfer Mode active on '{Active.AdapterName}' ({Active.LocalIp}, {Active.LinkText}).");
                Changed?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                await StopCoreAsync("activation failed", swallow: true).ConfigureAwait(false);
                Changed?.Invoke();
                return false;
            }
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------------------------ deactivate

    public async Task<bool> DeactivateAsync(string reason = "stopped by user")
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Nothing applied and nothing left over: closing the app must not log a misleading "stopped".
            if (State == TransferModeState.Default && _net.Current == null && Active == null) return true;
            LastError = null;
            bool ok = await StopCoreAsync(reason, swallow: false).ConfigureAwait(false);
            Changed?.Invoke();
            return ok;
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> StopCoreAsync(string reason, bool swallow)
    {
        _idleTimer?.Dispose(); _idleTimer = null; AutoRevertDeadlineUtc = null;
        try { await _discovery.StopAsync().ConfigureAwait(false); } catch { }
        try { await _transfer.StopListeningAsync().ConfigureAwait(false); } catch { }
        try
        {
            await _net.RevertAsync(reason).ConfigureAwait(false);
            Active = null;
            _audit.Log(AuditCategory.System, "TransferModeStopped", $"Transfer Mode stopped ({reason}).");
            KillWatchdog();            // only after a CLEAN revert; otherwise it keeps guarding recovery.json
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            if (!swallow) return false;
            return false;
        }
    }

    /// <summary>Called from window-closing / process-exit hooks. Never throws.</summary>
    public async Task ShutdownAsync()
    {
        try { await DeactivateAsync("application closing").ConfigureAwait(false); } catch { }
        try { await _audit.FlushAsync().ConfigureAwait(false); } catch { }
    }

    // ------------------------------------------------------------------------------------ idle auto-revert

    private void StartIdleTimer()
    {
        _idleTimer?.Dispose();
        _idleTimer = new Timer(_ => CheckIdle(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        UpdateDeadline();
    }

    private void UpdateDeadline()
    {
        int minutes = _settings.Current.AutoRevertMinutes;
        AutoRevertDeadlineUtc = minutes > 0 ? _transfer.LastActivityUtc.AddMinutes(minutes) : null;
    }

    private void CheckIdle()
    {
        if (State != TransferModeState.Active) return;
        if (_transfer.ActiveJobCount > 0) _transfer.TouchActivity();
        UpdateDeadline();
        if (AutoRevertDeadlineUtc is { } d && DateTime.UtcNow >= d)
        {
            _ = Task.Run(async () =>
            {
                _audit.Log(AuditCategory.System, "AutoRevert", $"No activity for {_settings.Current.AutoRevertMinutes} min - reverting automatically.", "Warning");
                await DeactivateAsync("idle timeout").ConfigureAwait(false);
            });
        }
    }

    // ------------------------------------------------------------------------------------ watchdog

    private Process? TryLaunchWatchdog()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe == null) return null;
            return Process.Start(new ProcessStartInfo(exe, $"{Watchdog.Arg} {Environment.ProcessId}")
            { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex)
        {
            _audit.Log(AuditCategory.System, "WatchdogStart", "Could not start the revert watchdog: " + ex.Message, "Warning");
            return null;
        }
    }

    private void KillWatchdog()
    {
        try { if (_watchdog is { HasExited: false }) _watchdog.Kill(); } catch { }
        try { _watchdog?.Dispose(); } catch { }
        _watchdog = null;
    }
}

/// <summary>
/// Out-of-process safety net. The app starts itself as "AirBridge.exe --watchdog &lt;pid&gt;" when Transfer Mode turns on.
/// If the main process dies in ANY way (crash, Task Manager, bluescreen-less kill) the watchdog notices and reverts
/// using recovery.json. (A power cut kills both - that case is handled by the start-up recovery on the next launch.)
/// </summary>
public static class Watchdog
{
    public const string Arg = "--watchdog";

    public static async Task<int> RunAsync(int ownerPid)
    {
        try
        {
            using var owner = Process.GetProcessById(ownerPid);
            await owner.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (ArgumentException) { /* already gone */ }

        await Task.Delay(1500).ConfigureAwait(false);       // let a graceful shutdown finish its own revert first
        var audit = new AuditDatabase();
        try
        {
            audit.Initialize();
            var net = new NetworkStateManager(audit, new FirewallService(), new RecoveryStore());
            await net.RecoverIfDirtyAsync().ConfigureAwait(false);
            return 0;
        }
        catch { return 1; }
        finally
        {
            try { await audit.FlushAsync().ConfigureAwait(false); await audit.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
