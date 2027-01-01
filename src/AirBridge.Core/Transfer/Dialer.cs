using System.Net;
using System.Net.Sockets;

namespace AirBridge.Core.Transfer;

/// <summary>
/// Connects to another PC. It may have several addresses (cable and Wi-Fi); they are tried a quarter of a second apart and the first one that
/// answers wins. If none does, the other PC is asked to connect to this one instead: firewalls keep connections out, not in. Who is who is
/// checked afterwards by certificate in any case.
/// </summary>
internal static class Dialer
{
    /// <param name="call">Asks the other PC to connect to this one; null = not possible.</param>
    public static async Task<(TcpClient Tcp, bool ByCall)> ConnectAsync(PeerEndpoint peer, Func<PeerEndpoint, CancellationToken, Task<TcpClient>>? call, bool heard, CancellationToken ct)
    {
        var addresses = new[] { peer.Address }.Concat(peer.Others ?? Array.Empty<IPAddress>()).Distinct().ToList();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(8));
        bool refused = false;

        async Task<(TcpClient, bool)?> TryAsync(IPAddress address, int index)
        {
            try
            {
                if (index > 0) await Task.Delay(250 * index, stop.Token).ConfigureAwait(false);
                return (await Wire.ConnectAsync(address, peer.Port, stop.Token).ConfigureAwait(false), false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
            {
                if (ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused }) refused = true;
                return null;
            }
        }

        async Task<(TcpClient, bool)?> CallAsync()
        {
            try
            {
                if (!peer.ByCall) await Task.Delay(1500, stop.Token).ConfigureAwait(false);
                return (await call!(peer, stop.Token).ConfigureAwait(false), true);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { return null; }
        }

        var open = addresses.Select(TryAsync).ToList();
        if (call != null) open.Add(CallAsync());
        (TcpClient, bool)? winner = null;
        while (open.Count > 0 && winner == null)
        {
            var done = await Task.WhenAny(open).ConfigureAwait(false);
            open.Remove(done);
            winner = await done.ConfigureAwait(false);
        }
        stop.Cancel();
        foreach (var late in open) _ = late.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result?.Item1.Dispose(); }, TaskScheduler.Default);
        if (winner is { } w) return w;
        ct.ThrowIfCancellationRequested();
        throw new CannotReachException(Explain(peer.Name, refused, heard || addresses.Any(a => ArpHelper.TryResolveMac(a) != null)));
    }

    /// <summary>What a person can do about it, instead of "timeout".</summary>
    internal static string Explain(string name, bool refused, bool present) =>
        refused ? $"{name} is there, but AirBridge is not receiving on it. Start Transfer Mode on that PC."
        : present ? $"{name} is there, but it lets no connection in and could not connect back. Install AirBridge 1.6 with its Setup on both PCs and leave \"Allow AirBridge in Windows Firewall\" ticked. If one of them has another antivirus (McAfee, Norton...), allow AirBridge in it."
        : $"{name} cannot be reached. It may be asleep or its cable unplugged, or this Wi-Fi keeps devices apart (guest and office networks do).";
}

/// <summary>No connection at all; the message explains what to do.</summary>
internal sealed class CannotReachException : Exception { public CannotReachException(string message) : base(message) { } }
