using System.Net;
using System.Net.Sockets;

namespace AirBridge.Core.Infrastructure;

/// <summary>
/// Opens TCP connections through the adapter that the other device is really behind. Two PCs on a plain cable give themselves addresses from
/// 169.254.x.x, and so does every other adapter without a router (virtual machines, VPNs, a second cable). Windows then has several equal
/// ways to the same address and may take the wrong one: the device is found, because announcements go out on every adapter, but nothing can
/// be sent to it. A connection that starts from a fixed local address leaves through the adapter of that address.
/// </summary>
public static class Wire
{
    /// <summary>Addresses of this PC in the network of the other device, a cable before Wi-Fi.</summary>
    public static List<IPAddress> SourcesFor(IPAddress remote) => IPAddress.IsLoopback(remote) ? new()
        : LocalNet.Addresses().Where(a => a.Contains(remote)).OrderBy(a => a.IsWireless).Select(a => a.Address).ToList();

    /// <summary>The first way that answers wins. Throws SocketException like TcpClient does.</summary>
    public static async Task<TcpClient> ConnectAsync(IPAddress remote, int port, CancellationToken ct)
    {
        var sources = SourcesFor(remote).Cast<IPAddress?>().ToList();
        sources.Add(null);                                                       // let Windows choose: behind a router, or an adapter we do not count
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? error = null;

        async Task<TcpClient?> TryAsync(IPAddress? source, int index)
        {
            TcpClient? tcp = null;
            try
            {
                if (index > 0) await Task.Delay(source == null ? 700 : 200 * index, stop.Token).ConfigureAwait(false);
                tcp = source == null ? new TcpClient(AddressFamily.InterNetwork) : new TcpClient(new IPEndPoint(source, 0));
                tcp.NoDelay = true;
                await tcp.ConnectAsync(remote, port, stop.Token).ConfigureAwait(false);
                return tcp;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // "Refused" comes from the device itself and says more than a time-out on another adapter.
                if (ex is SocketException s && (error is not SocketException e || s.SocketErrorCode == SocketError.ConnectionRefused || e.SocketErrorCode == SocketError.AddressNotAvailable)) error = ex;
                tcp?.Dispose();
                return null;
            }
        }

        var open = sources.Select(TryAsync).ToList();
        TcpClient? winner = null;
        while (open.Count > 0 && winner == null)
        {
            var done = await Task.WhenAny(open).ConfigureAwait(false);
            open.Remove(done);
            winner = await done.ConfigureAwait(false);
            if (winner == null && error is SocketException { SocketErrorCode: SocketError.ConnectionRefused }) break;      // it is there and says no
        }
        stop.Cancel();
        foreach (var late in open) _ = late.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result?.Dispose(); }, TaskScheduler.Default);
        if (winner != null) return winner;
        ct.ThrowIfCancellationRequested();
        throw error ?? new SocketException((int)SocketError.TimedOut);
    }
}
