namespace AirBridge.Core.Network;

/// <summary>Receives audit lines. Implemented by the database, and by the elevated helper, which forwards them to the app.</summary>
public interface IAuditSink
{
    void Log(AuditEntry entry);
}

/// <summary>
/// "Change the Windows network settings and put them back". <see cref="NetworkStateManager"/> does it (needs admin rights);
/// <see cref="HelperClient"/> is the unelevated app's side and asks the helper process to do it.
/// </summary>
public interface INetworkState
{
    TransferModeState State { get; }
    RecoveryState? Current { get; }
    event Action<TransferModeState>? StateChanged;

    IReadOnlyList<AdapterCandidate> DetectCandidates();
    Task<ActivationResult> ActivateAsync(NetworkActivationOptions options, CancellationToken ct = default);
    Task RevertAsync(string reason);
}
