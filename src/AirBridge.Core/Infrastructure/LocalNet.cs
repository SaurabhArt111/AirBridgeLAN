using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AirBridge.Core.Infrastructure;

/// <summary>One IPv4 address of this PC on an adapter that leads to other devices.</summary>
public sealed record LocalAddress(NetworkInterface Nic, IPAddress Address, IPAddress Mask, bool HasGateway)
{
    public bool IsWireless => Nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
    public bool Contains(IPAddress other) => IPv4Util.Network(other, Mask).Equals(IPv4Util.Network(Address, Mask));
}

/// <summary>
/// The networks this PC is in right now. A PC is often in two at once (cable and Wi-Fi), and nobody can know which of them the other device
/// uses, so AirBridge works on all of them.
/// </summary>
public static class LocalNet
{
    private static readonly object Lock = new();
    private static List<LocalAddress> _cache = new();
    private static long _until;

    public static List<LocalAddress> Addresses()
    {
        lock (Lock)
        {
            if (Environment.TickCount64 < _until) return _cache;
            var list = new List<LocalAddress>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (n.OperationalStatus != OperationalStatus.Up || !LinkInfo.IsUsableType(n) || LinkInfo.IsLikelyVirtual(n)) continue;
                    var p = n.GetIPProperties();
                    bool gateway = p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    list.AddRange(p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask != null && !a.IPv4Mask.Equals(IPAddress.Any))
                        .Select(a => new LocalAddress(n, a.Address, a.IPv4Mask, gateway)));
                }
                catch (NetworkInformationException) { /* the adapter is just disappearing */ }
            }
            _cache = list; _until = Environment.TickCount64 + 2000;
            return list;
        }
    }

    /// <summary>The addresses to work on: all, or only the given one (tests).</summary>
    internal static List<IPAddress> Use(IPAddress? only) => only != null ? new() { only } : Addresses().Select(a => a.Address).ToList();

    public static bool IsMine(IPAddress address) => IPAddress.IsLoopback(address) || Addresses().Any(a => a.Address.Equals(address));

    /// <summary>The adapter that Windows uses to reach a device, e.g. "1 Gbps Ethernet". Empty if unknown.</summary>
    public static string LinkTowards(IPAddress remote)
    {
        if (Wire.SourcesFor(remote) is [var source, ..] && LinkInfo.FindByLocalAddress(source) is { } own) return LinkInfo.Describe(own);
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(remote, 9);                          // sends nothing, only looks up the route
            return LinkInfo.FindByLocalAddress(((IPEndPoint)s.LocalEndPoint!).Address) is { } nic ? LinkInfo.Describe(nic) : "";
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException) { return ""; }
    }

    /// <summary>The address a phone can most likely reach: the network with the router, or the hotspot of this PC.</summary>
    public static IPAddress? ForPhones() => Addresses().Where(a => !IPv4Util.IsLinkLocal(a.Address))
        .OrderByDescending(a => a.HasGateway).ThenByDescending(a => a.IsWireless).Select(a => a.Address).FirstOrDefault() ?? Addresses().Select(a => a.Address).FirstOrDefault();

    /// <summary>The address of this PC in the Wi-Fi it opened itself, looked up right now.</summary>
    public static IPAddress? OwnWifi()
    {
        lock (Lock) _until = 0;
        return Addresses().FirstOrDefault(a => a.Nic.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) && !IPv4Util.IsLinkLocal(a.Address))?.Address;
    }

    /// <summary>All other addresses of the small networks around this PC (at most 254 per adapter), for networks that swallow broadcasts.</summary>
    public static IEnumerable<IPAddress> Neighbours(LocalAddress a)
    {
        if (IPv4Util.IsLinkLocal(a.Address)) yield break;                        // 65,000 addresses; broadcasts work on a plain cable
        uint own = IPv4Util.ToUInt(a.Address), mask = IPv4Util.ToUInt(a.Mask) | 0xFFFFFF00;
        uint net = own & mask, last = net | ~mask;
        for (uint i = net + 1; i < last; i++) if (i != own) yield return IPv4Util.FromUInt(i);
    }
}
