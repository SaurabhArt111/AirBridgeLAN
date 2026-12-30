using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AirBridge.Core.Network;

/// <summary>
/// The elevated half of AirBridge: "AirBridge.exe --helper &lt;pipe&gt; &lt;app pid&gt;", started through UAC when Transfer Mode turns on.
/// It parses no network data. It changes the adapter, network profile and firewall, puts them back on request - and also when the app
/// disappears for any reason, because then the pipe closes. (A power cut is covered by recovery.json at the next start.)
/// </summary>
public sealed class HelperServer : IAuditSink
{
    public const string Arg = "--helper";

    private readonly HelperPipe _pipe;
    private readonly INetworkState _net;
    private readonly Func<bool, Task<string>> _menu;
    private readonly Action<bool> _allow;
    private readonly RecoveryStore _store;
    private readonly List<AuditEntry> _undelivered = new();
    private readonly object _lock = new();
    private Task _sending = Task.CompletedTask;
    private bool _appGone;

    /// <param name="net">Gets this object as its audit sink, hence a factory.</param>
    /// <param name="menu">Adds/removes the right-click menu; returns a message for the person ("" = fine).</param>
    public HelperServer(Stream pipe, Func<IAuditSink, RecoveryStore, INetworkState> net, Func<bool, Task<string>> menu, Action<bool>? allow = null)
    {
        _allow = allow ?? new FirewallService().SetPermanent;
        _pipe = new HelperPipe(pipe, fromApp: true);
        _store = new RecoveryStore();
        _net = net(this, _store);
        _menu = menu;
        _net.StateChanged += s => Post(new HelperEvent { Ev = "state", State = s, Recovery = _net.Current });
    }

    public static bool TryParseArgs(string[] args, out string pipe, out int appPid)
    {
        pipe = ""; appPid = 0;
        if (args.Length != 3 || args[0] != Arg || !Regex.IsMatch(args[1], "^AirBridge\\.[0-9a-f]{32}$") || !int.TryParse(args[2], out appPid)) return false;
        pipe = args[1];
        return true;
    }

    // ------------------------------------------------------------------------------------ to the app

    public void Log(AuditEntry entry) => Post(new HelperEvent { Ev = "audit", Entry = entry });

    /// <summary>Keeps the order, never throws: reverting must go on even if nobody listens any more.</summary>
    private void Post(HelperEvent e)
    {
        lock (_lock)
        {
            if (_appGone) { if (e.Entry != null) _undelivered.Add(e.Entry); return; }
            // Serialize now: the recovery state keeps changing while the message waits its turn.
            byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(e, HelperPipe.Json);
            var copy = JsonSerializer.Deserialize<HelperEvent>(snapshot, HelperPipe.Json)!;
            _sending = _sending.ContinueWith(async _ =>
            {
                try { using var t = new CancellationTokenSource(TimeSpan.FromSeconds(20)); await _pipe.SendAsync(copy, t.Token).ConfigureAwait(false); }
                catch { lock (_lock) { _appGone = true; if (copy.Entry != null) _undelivered.Add(copy.Entry); } }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
    }

    // ------------------------------------------------------------------------------------ main loop

    public async Task RunAsync(CancellationToken appExited)
    {
        // Left over from a power cut or a killed helper? Put things back before anything else.
        await RecoverAsync().ConfigureAwait(false);
        if (_net.Current != null) Post(new HelperEvent { Ev = "state", State = _net.State, Recovery = _net.Current });
        try
        {
            while (await _pipe.ReceiveAsync<HelperRequest>(appExited).ConfigureAwait(false) is { } r)
            {
                if (r.Cmd == "exit") { if (_net.Current == null) { await FlushAsync().ConfigureAwait(false); return; } break; }
                HelperEvent answer;
                try { answer = await HandleAsync(r).ConfigureAwait(false); }
                catch (Exception ex) { answer = new HelperEvent { Error = ex.Message }; }
                answer.Ev = "result"; answer.State = _net.State; answer.Recovery = _net.Current;
                Post(answer);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { }

        // The app is gone (closed, crashed, killed) or talks nonsense: restore everything, then leave.
        if (_net.Current != null)
        {
            await FlushAsync().ConfigureAwait(false);
            lock (_lock) _appGone = true;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { await _net.RevertAsync("AirBridge closed unexpectedly").ConfigureAwait(false); break; }
                catch { await Task.Delay(2000).ConfigureAwait(false); }        // recovery.json stays if all attempts fail
            }
            SaveReport();
        }
        await FlushAsync().ConfigureAwait(false);
    }

    private async Task<HelperEvent> HandleAsync(HelperRequest r)
    {
        switch (r.Cmd)
        {
            case "activate":
                var options = r.Options ?? throw new NetworkStateException("Invalid request.");
                options.Validate();
                return new HelperEvent { Ok = true, Activation = await _net.ActivateAsync(options).ConfigureAwait(false) };
            case "revert":
                await _net.RevertAsync(r.Reason is { Length: > 0 and <= 200 } reason ? reason : "stopped").ConfigureAwait(false);
                return new HelperEvent { Ok = true };
            case "recover":
                if (!await RecoverAsync().ConfigureAwait(false) && _store.Load() != null) throw new NetworkStateException("The network settings could not be restored yet.");
                return new HelperEvent { Ok = true };
            case "menu":
                return new HelperEvent { Ok = true, Text = await _menu(r.Add).ConfigureAwait(false) };
            case "firewall":
                _allow(r.Add);
                return new HelperEvent { Ok = true };
            case "legacy":
                return new HelperEvent { Ok = true, Legacy = LegacyFolder.Read() };
            case "legacy-delete":
                LegacyFolder.Delete();
                return new HelperEvent { Ok = true };
            default: throw new NetworkStateException("Unknown request.");
        }
    }

    private async Task<bool> RecoverAsync()
    {
        var left = _store.Load();
        if (left == null || OwnerIsAlive(left)) return false;
        Log(new AuditEntry { Category = AuditCategory.System, Action = "CrashRecovery", Status = "Warning",
            Summary = $"Previous session ended while Transfer Mode was '{left.Phase}'. Restoring network defaults." });
        try { await _net.RevertAsync("crash / power-loss recovery").ConfigureAwait(false); return true; }
        catch { return false; }                              // already logged, and the state says "Error"
    }

    /// <summary>A helper of an earlier run may still be restoring things.</summary>
    internal static bool OwnerIsAlive(RecoveryState s)
    {
        if (s.OwnerPid == Environment.ProcessId) return true;
        try
        {
            using var p = Process.GetProcessById(s.OwnerPid);
            return !p.HasExited && p.ProcessName.StartsWith("AirBridge", StringComparison.OrdinalIgnoreCase) && p.StartTime.ToUniversalTime() <= s.StartedUtc.AddMinutes(1);
        }
        catch { return false; }
    }

    private async Task FlushAsync()
    {
        Task last; lock (_lock) last = _sending;
        await Task.WhenAny(last, Task.Delay(3000)).ConfigureAwait(false);
    }

    private void SaveReport()
    {
        List<AuditEntry> entries; lock (_lock) entries = _undelivered.ToList();
        if (entries.Count == 0) return;
        try
        {
            AppPaths.EnsureMachineDir();
            File.WriteAllText(AppPaths.HelperReportFile, JsonSerializer.Serialize(new HelperReport { Entries = entries }, HelperPipe.Json));
        }
        catch { /* the report is only information */ }
    }
}

/// <summary>Reads and removes the data folder of AirBridge 1.0/1.1. Runs in the helper: the folder is for administrators only.</summary>
internal static class LegacyFolder
{
    private static string? File_(string name, long max)
    {
        var f = new FileInfo(Path.Combine(AppPaths.LegacyDir, name));
        return f.Exists && f.Length <= max && (f.Attributes & FileAttributes.ReparsePoint) == 0 ? f.FullName : null;
    }

    public static LegacyData Read()
    {
        var d = new LegacyData();
        if (!AppPaths.IsAdminOwned(new DirectoryInfo(AppPaths.LegacyDir))) return d;
        static byte[] Open(string file) => System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(file), null, System.Security.Cryptography.DataProtectionScope.LocalMachine);
        if (File_("settings.json", 1 << 20) is { } settings) d.Settings = File.ReadAllText(settings);
        if (File_("device.pfx.dpapi", 1 << 20) is { } pfx) try { d.DevicePfx = Open(pfx); } catch { }
        // A write-ahead file that was never merged would be missing from the copy; the old app merges it when it closes.
        if (File_("audit.key", 1 << 20) is { } key && File_("audit.db", 128L << 20) is { } db)
            try { d.DatabaseKey = System.Text.Encoding.UTF8.GetString(Open(key)); d.Database = File.ReadAllBytes(db); } catch { d.Database = null; }
        return d;
    }

    public static void Delete()
    {
        var dir = new DirectoryInfo(AppPaths.LegacyDir);
        // Never while 1.1 still has something to put back.
        if (AppPaths.IsAdminOwned(dir) && !File.Exists(Path.Combine(dir.FullName, "recovery.json"))) dir.Delete(recursive: true);
    }
}
