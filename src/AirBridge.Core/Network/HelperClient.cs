using System.Text.Json;

namespace AirBridge.Core.Network;

/// <summary>The unelevated app's side: starts the helper when it is needed (one UAC prompt per Transfer Mode) and mirrors its state.</summary>
public sealed class HelperClient : INetworkState
{
    private readonly IAuditSink _audit;
    private readonly Func<CancellationToken, Task<Stream>> _connect;
    private readonly RecoveryStore _store = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Stream? _stream;
    private HelperPipe? _pipe;
    private TaskCompletionSource<HelperEvent>? _answer;

    public TransferModeState State { get; private set; } = TransferModeState.Default;
    public RecoveryState? Current { get; private set; }
    public event Action<TransferModeState>? StateChanged;

    /// <param name="connect">Starts the helper; replaced in tests.</param>
    public HelperClient(IAuditSink audit, Func<CancellationToken, Task<Stream>>? connect = null)
    {
        _audit = audit; _connect = connect ?? HelperHost.StartAsync;
    }

    public bool IsConnected => _pipe != null;

    public IReadOnlyList<AdapterCandidate> DetectCandidates() => NetworkStateManager.Detect();

    private void Set(TransferModeState s, RecoveryState? recovery)
    {
        bool changed = State != s;
        State = s; Current = recovery;
        if (changed) StateChanged?.Invoke(s);
    }

    // ------------------------------------------------------------------------------------ requests

    public async Task<ActivationResult> ActivateAsync(NetworkActivationOptions options, CancellationToken ct = default)
    {
        if (State == TransferModeState.Default) Set(TransferModeState.Applying, null);        // while the UAC prompt is on screen
        try
        {
            var r = await RequestAsync(new HelperRequest { Cmd = "activate", Options = options }, ct).ConfigureAwait(false);
            return r.Activation ?? throw new NetworkStateException("The AirBridge helper gave no answer.");
        }
        catch
        {
            if (State == TransferModeState.Applying) Set(TransferModeState.Default, null);
            await ReleaseAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task RevertAsync(string reason)
    {
        if (_pipe == null && _store.Load() == null) { Set(TransferModeState.Default, null); return; }
        await RequestAsync(new HelperRequest { Cmd = _pipe != null ? "revert" : "recover", Reason = reason.Length > 200 ? reason[..200] : reason }, default).ConfigureAwait(false);
        await ReleaseAsync().ConfigureAwait(false);
    }

    /// <summary>Adds or removes "Send with AirBridge" for all users of this PC (needs admin rights).</summary>
    public async Task<string> ChangeMenuAsync(bool add) => (await RequestAsync(new HelperRequest { Cmd = "menu", Add = add }, default, thenRelease: true).ConfigureAwait(false)).Text ?? "";

    /// <summary>Lets this app receive in local networks from now on without asking for administrator rights each time (or takes that back).</summary>
    public Task SetAllowedAsync(bool on) => RequestAsync(new HelperRequest { Cmd = "firewall", Add = on }, default, thenRelease: true);

    public async Task<LegacyData> ReadLegacyAsync() => (await RequestAsync(new HelperRequest { Cmd = "legacy" }, default).ConfigureAwait(false)).Legacy ?? new LegacyData();
    public Task DeleteLegacyAsync() => RequestAsync(new HelperRequest { Cmd = "legacy-delete" }, default, thenRelease: true);

    /// <summary>The helper is not kept around once nothing is changed any more.</summary>
    public async Task ReleaseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pipe == null || State is not TransferModeState.Default) return;
            try { using var t = new CancellationTokenSource(2000); await _pipe.SendAsync(new HelperRequest { Cmd = "exit" }, t.Token).ConfigureAwait(false); } catch { }
            var s = _stream; _stream = null; _pipe = null;
            if (s != null) await s.DisposeAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<HelperEvent> RequestAsync(HelperRequest request, CancellationToken ct, bool thenRelease = false)
    {
        HelperEvent e;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pipe == null)
            {
                var s = await _connect(ct).ConfigureAwait(false);
                _stream = s;
                var p = _pipe = new HelperPipe(s, fromApp: false);
                _ = Task.Run(() => ReadLoopAsync(p));
            }
            var answer = new TaskCompletionSource<HelperEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            _answer = answer;
            try { await _pipe.SendAsync(request, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { Disconnected(_pipe); }
            e = await answer.Task.WaitAsync(TimeSpan.FromMinutes(3), CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException) { throw new NetworkStateException("The AirBridge helper is taking too long. Close AirBridge to let it restore the settings."); }
        finally { _answer = null; _gate.Release(); }
        if (thenRelease) await ReleaseAsync().ConfigureAwait(false);
        if (!e.Ok) throw new NetworkStateException(e.Error ?? "The AirBridge helper reported an error.");
        return e;
    }

    private async Task ReadLoopAsync(HelperPipe pipe)
    {
        try
        {
            while (await pipe.ReceiveAsync<HelperEvent>(CancellationToken.None).ConfigureAwait(false) is { } e)
            {
                if (e.Ev == "audit") { if (e.Entry != null) _audit.Log(e.Entry); continue; }
                Set(e.State, e.Recovery);
                if (e.Ev == "result") _answer?.TrySetResult(e);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException or InvalidDataException or OperationCanceledException) { }
        Disconnected(pipe);
    }

    private void Disconnected(HelperPipe pipe)
    {
        if (!ReferenceEquals(_pipe, pipe)) return;             // a planned goodbye
        _pipe = null; _stream = null;
        // Ended while settings were changed: whatever the file on disk says is the truth.
        var left = _store.Load();
        Set(left == null ? TransferModeState.Default : TransferModeState.Error, left);
        _answer?.TrySetResult(new HelperEvent { Error = "The AirBridge helper stopped unexpectedly." });
    }

    // ------------------------------------------------------------------------------------ app start

    /// <summary>Did the last session leave changed settings behind? Needs no admin rights: the recovery file is readable.</summary>
    public async Task<bool> FindLeftoversAsync()
    {
        for (int i = 0; ; i++)
        {
            var left = _store.Load();
            if (left == null) return false;
            // The helper of a crashed session restores things by itself; give it a moment.
            if (i < 20 && HelperServer.OwnerIsAlive(left)) { await Task.Delay(500).ConfigureAwait(false); continue; }
            Set(TransferModeState.Error, left);
            return true;
        }
    }

    /// <summary>Log lines the helper could not deliver because the app was gone; null if there are none newer than <paramref name="lastSeen"/>.</summary>
    public static HelperReport? ReadReport(string lastSeen)
    {
        try
        {
            if (!File.Exists(AppPaths.HelperReportFile)) return null;
            var r = JsonSerializer.Deserialize<HelperReport>(File.ReadAllText(AppPaths.HelperReportFile), HelperPipe.Json);
            return r != null && r.Id != lastSeen && r.Entries.Count > 0 ? r : null;
        }
        catch { return null; }
    }
}
