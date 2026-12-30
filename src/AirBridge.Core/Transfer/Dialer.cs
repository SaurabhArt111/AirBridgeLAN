using System.Net;
using System.Net.Sockets;

namespace AirBridge.Core.Transfer;

/// <summary>
/// Connects to another PC. It may have several addresses (cable and Wi-Fi); they are tried a quarter of a second apart and the first one that
/// answers wins. The certificate is checked afterwards in any case.
/// </summary>
internal static class Dialer
{
    public static async Task<TcpClient> ConnectAsync(PeerEndpoint peer, CancellationToken ct)
    {
        var addresses = new[] { peer.Address }.Concat(peer.Others ?? Array.Empty<IPAddress>()).Distinct().ToList();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(8));
        bool refused = false;

        async Task<TcpClient?> TryAsync(IPAddress address, int index)
        {
            var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                if (index > 0) await Task.Delay(250 * index, stop.Token).ConfigureAwait(false);
                await tcp.ConnectAsync(address, peer.Port, stop.Token).ConfigureAwait(false);
                return tcp;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
            {
                if (ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused }) refused = true;
                tcp.Dispose();
                return null;
            }
        }

        var open = addresses.Select(TryAsync).ToList();
        TcpClient? winner = null;
        while (open.Count > 0 && winner == null)
        {
            var done = await Task.WhenAny(open).ConfigureAwait(false);
            open.Remove(done);
            winner = await done.ConfigureAwait(false);
        }
        stop.Cancel();
        foreach (var late in open) _ = late.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result?.Dispose(); }, TaskScheduler.Default);
        if (winner != null) return winner;
        ct.ThrowIfCancellationRequested();
        throw new CannotReachException(Explain(peer.Name, refused, addresses.Any(a => ArpHelper.TryResolveMac(a) != null)));
    }

    /// <summary>What a person can do about it, instead of "timeout".</summary>
    internal static string Explain(string name, bool refused, bool present) =>
        refused ? $"{name} is there, but AirBridge is not receiving on it. Start Transfer Mode on that PC."
        : present ? $"{name} is in the network, but its firewall or antivirus blocks AirBridge. On that PC, install AirBridge 1.4 with its Setup, or stop and start Transfer Mode. If another antivirus is installed, allow AirBridge there."
        : $"{name} cannot be reached. It may be asleep, or this Wi-Fi keeps devices apart (guest and office networks do). A cable between the PCs always works.";
}

/// <summary>No connection at all; the message explains what to do.</summary>
internal sealed class CannotReachException : Exception { public CannotReachException(string message) : base(message) { } }
