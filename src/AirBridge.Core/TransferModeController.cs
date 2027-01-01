namespace AirBridge.Core;

/// <summary>
/// Orchestrates "Transfer Mode": network apply (through the elevated helper) → listeners → discovery, and the exact reverse on stop.
/// Any failure while activating rolls everything back, so the PC never stays half-configured.
/// </summary>
public sealed class TransferModeController
{
    private readonly HelperClient _net;
    private readonly PeerDiscoveryService _discovery;
    private readonly LocalSendService _phones;
    private readonly QuickShare.QuickShareService _quickShare;
    private readonly WebPage.WebPageService _page;
    private readonly FileTransferService _transfer;
    private readonly SettingsStore _settings;
    private readonly AuditDatabase _audit;
    private readonly DeviceCertificate _cert;
    private readonly DeviceIdentity _self;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _idleTimer;

    /// <summary>
    /// "Light": Setup has already allowed this app in the firewall, so nothing in Windows is changed and nobody is asked for administrator
    /// rights. Transfer Mode then only means that AirBridge listens and can be found.
    /// </summary>
    public bool IsLight { get; private set; }
    /// <summary>May this app receive as it is? Replaced in tests.</summary>
    internal Func<bool> IsAllowed { get; set; } = FirewallService.IsPermanentlyAllowed;
    private string? _adapterId;

    public TransferModeState State => IsLight ? TransferModeState.Active : _net.State;
    public ActivationResult? Active { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? AutoRevertDeadlineUtc { get; private set; }
    /// <summary>The helper had to restore the settings because the last session ended abnormally.</summary>
    public bool RecoveredOnStartup { get; private set; }

    public event Action? Changed;

    public TransferModeController(HelperClient net, PeerDiscoveryService discovery, FileTransferService transfer, LocalSendService phones,
        QuickShare.QuickShareService quickShare, WebPage.WebPageService page,
        SettingsStore settings, AuditDatabase audit, DeviceCertificate cert, DeviceIdentity self)
    {
        _net = net; _discovery = discovery; _transfer = transfer; _phones = phones; _quickShare = quickShare; _page = page; _settings = settings; _audit = audit; _cert = cert; _self = self;
        _net.StateChanged += _ => Changed?.Invoke();
    }

    public IReadOnlyList<AdapterCandidate> DetectAdapters() => _net.DetectCandidates();
    public RecoveryState? RecoveryState => _net.Current;

    // ------------------------------------------------------------------------------------ start-up recovery

    /// <param name="mayAsk">False when started hidden at sign-in: do not greet the person with a UAC prompt.</param>
    public async Task RecoverOnStartupAsync(bool mayAsk)
    {
        if (HelperClient.ReadReport(_settings.Current.LastHelperReport) is { } report)
        {
            foreach (var e in report.Entries) _audit.Log(e);
            _settings.Current.LastHelperReport = report.Id;
            _settings.Save(raiseChanged: false);
            RecoveredOnStartup = true;
        }
        if (await _net.FindLeftoversAsync().ConfigureAwait(false))
        {
            LastError = "The last session ended before your network settings were put back. Press Stop & Revert to restore them.";
            Changed?.Invoke();
            if (mayAsk && await DeactivateAsync("crash / power-loss recovery").ConfigureAwait(false)) RecoveredOnStartup = true;
        }
        Changed?.Invoke();
    }

    /// <summary>The cause of the last message is gone.</summary>
    public void DismissError()
    {
        if (LastError == null || State == TransferModeState.Error) return;
        LastError = null;
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------------------------ activate

    /// <summary>At the start of the app: be ready like any other sharing app, but never greet the person with a UAC prompt.</summary>
    public async Task<bool> ActivateQuietlyAsync()
    {
        if (State != TransferModeState.Default || _net.Current != null || _settings.Current.ForceTransferSubnet || !await Task.Run(IsAllowed).ConfigureAwait(false)) return false;
        return await ActivateAsync().ConfigureAwait(false);
    }

    private ActivationResult Describe(string? adapterId)
    {
        var adapters = _net.DetectCandidates();
        var here = LocalNet.Addresses();
        // The one the person picked, otherwise a cable with an address, otherwise Wi-Fi.
        var a = adapters.FirstOrDefault(x => x.Id == adapterId && here.Any(h => h.Nic.Id == x.Id)) ?? adapters.FirstOrDefault(x => here.Any(h => h.Nic.Id == x.Id));
        var ip = here.FirstOrDefault(h => h.Nic.Id == a?.Id);
        if (a == null || ip == null) return new ActivationResult { AdapterName = "", LinkText = "No connection yet" };
        return new ActivationResult
        {
            AdapterName = a.Name, AdapterId = a.Id, LocalIp = ip.Address.ToString(), SubnetMask = ip.Mask.ToString(), SubnetCidr = IPv4Util.Cidr(ip.Address, ip.Mask),
            Mac = a.Mac, LinkText = a.LinkText, LinkSpeedBps = a.SpeedBps, Kind = a.Kind,
        };
    }

    /// <summary>A cable was plugged in or the Wi-Fi changed while Transfer Mode is on. The services notice that themselves.</summary>
    public void RefreshConnection()
    {
        if (!IsLight || Active == null) return;
        var now = Describe(_adapterId);
        if (now.AdapterId == Active.AdapterId && now.LocalIp == Active.LocalIp && now.LinkText == Active.LinkText) return;
        Active = now;
        Changed?.Invoke();
    }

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
                _adapterId = adapterId;
                bool light = !s.ForceTransferSubnet && _net.Current == null && await Task.Run(IsAllowed).ConfigureAwait(false);
                if (light) { Active = Describe(adapterId); IsLight = true; }
                else Active = await _net.ActivateAsync(new NetworkActivationOptions
                {
                    PreferredAdapterId = adapterId, TransferPort = s.TransferPort, DiscoveryPort = s.DiscoveryPort,
                    LocalSendPort = s.PhonesEnabled ? s.PhonesPort : null,
                    QuickSharePort = s.QuickShareEnabled ? s.QuickSharePort : null, PagePort = s.PagePort, ForceTransferSubnet = s.ForceTransferSubnet, DeviceSeed = _self.Id,
                }).ConfigureAwait(false);

                _transfer.StartListening();
                _transfer.Ring = _discovery.Ring; _transfer.IsHeard = _discovery.IsHeard;
                _discovery.Answer = _transfer.AnswerAsync; _discovery.TestCall = p => _transfer.TestCallAsync(PeerEndpoint.From(p));
                _discovery.Start(s.DiscoveryPort, s.TransferPort, _cert.Fingerprint);
                LastError = Active.Warnings.FirstOrDefault(w => w.StartsWith("Windows Firewall", StringComparison.Ordinal));
                if (s.PhonesEnabled)
                {
                    try { _phones.Start(s.PhonesPort); }
                    catch (System.Net.Sockets.SocketException ex)
                    {
                        // Usually the LocalSend app itself is open on this PC. PC-to-PC transfers still work.
                        LastError = $"Phones cannot connect: port {s.PhonesPort} is in use on this PC. Close the LocalSend app, or change the port in Settings.";
                        _audit.Log(AuditCategory.System, "PhonesUnavailable", ex.Message, "Warning");
                    }
                }

                if (s.QuickShareEnabled)
                {
                    try { _quickShare.Start(s.QuickSharePort); }
                    catch (System.Net.Sockets.SocketException ex)
                    {
                        LastError ??= $"Quick Share is not available: port {s.QuickSharePort} is in use on this PC. Change it in Settings.";
                        _audit.Log(AuditCategory.System, "QuickShareUnavailable", ex.Message, "Warning");
                    }
                }

                _transfer.TouchActivity();
                if (!light) StartIdleTimer();               // nothing was changed, so there is nothing to put back after a while
                _audit.Log(AuditCategory.System, "TransferModeStarted",
                    (Active.LocalIp.Length > 0 ? $"Transfer Mode active on '{Active.AdapterName}' ({Active.LocalIp}, {Active.LinkText})" : "Transfer Mode active; this PC is not connected to a network yet") + $"{(light ? "; no Windows setting was changed" : "")}.");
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
            if (!IsLight && State == TransferModeState.Default && _net.Current == null && Active == null) return true;
            LastError = null;
            bool ok = await StopCoreAsync(reason, swallow: false).ConfigureAwait(false);
            Changed?.Invoke();
            return ok;
        }
        finally { _gate.Release(); }
    }

    private static async Task Quiet(Task t) { try { await t.ConfigureAwait(false); } catch { } }

    private async Task<bool> StopCoreAsync(string reason, bool swallow)
    {
        _idleTimer?.Dispose(); _idleTimer = null; AutoRevertDeadlineUtc = null;
        try { await _discovery.StopAsync().ConfigureAwait(false); } catch { }
        await Task.WhenAll(Quiet(_phones.StopAsync()), Quiet(_quickShare.StopAsync()), Quiet(_page.StopAsync())).ConfigureAwait(false);
        try { await _transfer.StopListeningAsync().ConfigureAwait(false); } catch { }
        bool wasLight = IsLight;
        IsLight = false;
        try
        {
            if (!wasLight || _net.Current != null) await _net.RevertAsync(reason).ConfigureAwait(false);
            if (Active != null) _audit.Log(AuditCategory.System, "TransferModeStopped", $"Transfer Mode stopped ({reason}).");
            Active = null;
            return true;
        }
        catch (Exception ex)
        {
            if (!swallow || LastError == null) LastError = ex.Message;
            return false;
        }
    }

    /// <summary>Called from window-closing / process-exit hooks. Never throws.</summary>
    public async Task ShutdownAsync()
    {
        // No helper = nothing of ours is active; do not end with a UAC prompt. Leftovers are offered again at the next start.
        if (_net.IsConnected || Active != null) try { await DeactivateAsync("application closing").ConfigureAwait(false); } catch { }
        try { await _audit.FlushAsync().ConfigureAwait(false); } catch { }
    }

    // ------------------------------------------------------------------------------------ idle auto-revert

    private void StartIdleTimer()
    {
        _idleTimer?.Dispose();
        _idleTimer = new Timer(_ => CheckIdle(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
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
}
