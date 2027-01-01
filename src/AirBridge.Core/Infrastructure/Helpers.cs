using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Core.Infrastructure;

/// <summary>Cross-process lock built on an exclusive file handle (usable across awaits, unlike Mutex).</summary>
public sealed class CrossProcessLock : IDisposable
{
    private FileStream? _fs;
    private CrossProcessLock(FileStream fs) => _fs = fs;

    public static async Task<CrossProcessLock> AcquireAsync(string path, TimeSpan timeout, CancellationToken ct = default)
    {
        AppPaths.EnsureMachineDir();
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                    1, FileOptions.DeleteOnClose);
                return new CrossProcessLock(fs);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose() { _fs?.Dispose(); _fs = null; }
}

/// <summary>DPAPI wrapper. User scope: only this Windows account can decrypt, not other users or services on the PC.</summary>
public static class Dpapi
{
    public static byte[] Protect(byte[] data) =>
        ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);

    public static byte[] Unprotect(byte[] data) =>
        ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
}

public static class IPv4Util
{
    public static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    public static IPAddress FromUInt(uint v) =>
        new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });

    public static IPAddress Network(IPAddress ip, IPAddress mask) => FromUInt(ToUInt(ip) & ToUInt(mask));

    public static IPAddress DirectedBroadcast(IPAddress ip, IPAddress mask) =>
        FromUInt(ToUInt(ip) | ~ToUInt(mask));

    public static int PrefixLength(IPAddress mask)
    {
        uint m = ToUInt(mask);
        int n = 0;
        while ((m & 0x80000000) != 0) { n++; m <<= 1; }
        return n;
    }

    /// <summary>10.x, 172.16-31.x and 192.168.x: networks that exist only around this PC.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168;
    }

    public static bool IsLinkLocal(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }

    public static bool Overlaps(IPAddress netA, IPAddress maskA, IPAddress netB, IPAddress maskB)
    {
        uint common = ToUInt(maskA) & ToUInt(maskB);
        return (ToUInt(netA) & common) == (ToUInt(netB) & common);
    }

    public static string Cidr(IPAddress ip, IPAddress mask) => $"{Network(ip, mask)}/{PrefixLength(mask)}";
}

public enum LinkKind { Ethernet, UsbEthernet, Usb4, WiFi }

public static class LinkInfo
{
    public static bool IsLikelyVirtual(NetworkInterface nic)
    {
        string d = (nic.Description + " " + nic.Name).ToLowerInvariant();
        if (d.Contains("wi-fi direct")) return false;          // "Microsoft Wi-Fi Direct Virtual Adapter": the mobile hotspot of this PC
        string[] markers = { "virtual", "vmware", "virtualbox", "hyper-v", "vethernet", "tap-", "tap ", "loopback",
            "bluetooth", "npcap", "wan miniport", "tunnel", "vpn", "wireguard", "tailscale", "zerotier", "docker", "wsl" };
        return markers.Any(d.Contains);
    }

    public static bool IsUsableType(NetworkInterface nic) =>
        nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.Wireless80211;

    public static string FormatSpeed(long bps)
    {
        if (bps <= 0) return "";
        if (bps >= 1_000_000_000) return $"{bps / 1_000_000_000.0:0.#} Gbps";
        return $"{bps / 1_000_000.0:0} Mbps";
    }

    /// <summary>e.g. "1 Gbps Ethernet", "20 Gbps USB4 / Thunderbolt" or "Wi-Fi 866 Mbps".</summary>
    public static string Describe(NetworkInterface nic) => Describe(KindOf(nic), nic.Speed);

    public static string Describe(LinkKind kind, long bps)
    {
        string speed = FormatSpeed(bps);
        if (kind == LinkKind.WiFi) return speed.Length > 0 ? $"Wi-Fi {speed}" : "Wi-Fi";
        string name = kind switch { LinkKind.Usb4 => "USB4 / Thunderbolt", LinkKind.UsbEthernet => "USB Ethernet", _ => "Ethernet" };
        return speed.Length > 0 ? $"{speed} {name}" : name;
    }

    public static LinkKind KindOf(NetworkInterface nic) =>
        KindOf(nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211, nic.Description + " " + nic.Name);

    /// <summary>
    /// A USB4 / Thunderbolt cable between two PCs shows up in Windows as an ordinary network adapter
    /// ("USB4(TM) P2P Network Adapter", "Thunderbolt(TM) Networking"), so everything else in AirBridge works unchanged.
    /// </summary>
    public static LinkKind KindOf(bool wireless, string description)
    {
        if (wireless) return LinkKind.WiFi;
        string d = description.ToLowerInvariant();
        if (d.Contains("usb4") || d.Contains("thunderbolt")) return LinkKind.Usb4;
        return d.Contains("usb") ? LinkKind.UsbEthernet : LinkKind.Ethernet;
    }

    /// <summary>Best payload rate a wired link can deliver, in MB/s (Ethernet + IP + TCP + TLS overhead is about 6 %).</summary>
    public static double MaxMBps(long bps) => bps / 8.0 * 0.94 / 1_000_000;

    public static string RateText(LinkKind kind, long bps)
    {
        if (bps <= 0) return "";
        double max = MaxMBps(bps) * (kind == LinkKind.WiFi ? 0.6 : 1);
        return $"{(kind == LinkKind.WiFi ? "up to" : "about")} {(max >= 1000 ? $"{max / 1000:0.0} GB/s" : $"{max:0} MB/s")}";
    }

    public static bool IsSlow(LinkKind kind, long bps) => bps > 0 && bps < (kind == LinkKind.WiFi ? 200_000_000 : 1_000_000_000);

    /// <summary>
    /// Both ends of a cable run at the speed of the slower one. If the other PC reports a slow adapter, that is the thing to replace.
    /// </summary>
    public static string SlowPeerHint(string name, string link)
    {
        var parts = link.Split(' ');
        if (parts.Length < 3 || parts[1] != "Mbps" || !double.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out double mbps) || mbps >= 1000) return "";
        bool usb = link.Contains("USB", StringComparison.Ordinal);
        return $"{name} is connected at {mbps:0} Mbps{(usb ? " through its USB network adapter" : "")}, which limits both PCs to about {MaxMBps((long)(mbps * 1e6)):0} MB/s. " +
               (usb ? "A USB 3 gigabit adapter there would be up to ten times faster." : "Try a Cat 5e or better cable, or another port.");
    }

    /// <summary>One sentence that turns the "Gbps" on the box into the "MB/s" people see while copying.</summary>
    public static string SpeedHint(LinkKind kind, long bps)
    {
        if (bps <= 0) return "";
        double max = MaxMBps(bps);
        string rate = max >= 1000 ? $"{max / 1000:0.0} GB/s" : $"{max:0} MB/s";
        return kind switch
        {
            LinkKind.WiFi when bps < 200_000_000 => $"This Wi-Fi link is slow ({FormatSpeed(bps)}), probably 2.4 GHz. Join the 5 or 6 GHz network, move closer to the router, or use a cable.",
            LinkKind.WiFi => "Wi-Fi delivers far less than its link rate, and through a router every byte is sent twice. A cable is faster.",
            LinkKind.Usb4 => "USB4 / Thunderbolt link: your SSDs are likely to be the limit, not the cable.",
            _ when bps < 1_000_000_000 => $"This link only negotiated {FormatSpeed(bps)} (about {rate}). Try another cable (Cat 5e or better) or port.",
            _ => $"{FormatSpeed(bps)} is at most about {rate} of files.",
        };
    }

    /// <summary>Parallel TCP/TLS streams that suit a link speed.</summary>
    public static int StreamsFor(long bps) => bps switch { > 6_000_000_000 => 8, > 1_500_000_000 => 6, _ => 4 };

    public static string FormatMac(PhysicalAddress? mac)
    {
        var b = mac?.GetAddressBytes() ?? Array.Empty<byte>();
        return b.Length == 0 ? "" : string.Join("-", b.Select(x => x.ToString("X2")));
    }

    public static NetworkInterface? FindByLocalAddress(IPAddress ip) =>
        NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(ip)));
}

/// <summary>Resolves a peer's MAC with ARP (works for same-subnet peers, i.e. exactly our use case).</summary>
public static class ArpHelper
{
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint physAddrLen);

    public static string? TryResolveMac(IPAddress ip)
    {
        if (!OperatingSystem.IsWindows() || ip.AddressFamily != AddressFamily.InterNetwork) return null;
        try
        {
            uint dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
            foreach (uint source in Wire.SourcesFor(ip).Select(s => BitConverter.ToUInt32(s.GetAddressBytes(), 0)).Append(0u))      // the right adapter, see Wire
            {
                var mac = new byte[6];
                uint len = 6;
                if (SendARP(dest, source, mac, ref len) == 0 && len == 6) return string.Join("-", mac.Select(b => b.ToString("X2")));
            }
            return null;
        }
        catch { return null; }
    }
}

public sealed record DeviceIdentity(string Id, string Name, string Os)
{
    public static DeviceIdentity Create(string deviceId)
    {
        var v = Environment.OSVersion.Version;
        string os = v.Major >= 10 && v.Build >= 22000 ? "Windows 11" : v.Major >= 10 ? "Windows 10" : "Windows";
        return new DeviceIdentity(deviceId, Environment.MachineName, $"{os} ({v.Major}.{v.Minor}.{v.Build})");
    }
}

public static class Hex
{
    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    public static string Utf8Sha256Hex(string s) => Sha256Hex(Encoding.UTF8.GetBytes(s));
}
