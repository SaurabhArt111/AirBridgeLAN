using System.Net;

namespace AirBridge.Core.Models;

public enum TransferModeState { Default, Applying, Active, Reverting, Error }

public static class AuditCategory
{
    public const string System = "System";
    public const string Peer = "Peer";
    public const string Transfer = "Transfer";
    public const string Security = "Security";
    public const string App = "App";
    public static readonly string[] All = { System, Peer, Transfer, Security, App };
}

/// <summary>One row of the activity/audit log. The same shape is used for writing, reading and export.</summary>
public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Category { get; set; } = AuditCategory.App;
    public string Action { get; set; } = "";
    public string Status { get; set; } = "OK";
    public string Summary { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }
    public string? PeerName { get; set; }
    public string? PeerIp { get; set; }
    public string? PeerMac { get; set; }
    public string? PeerDeviceId { get; set; }
    public string? Direction { get; set; }
    public string? FileName { get; set; }
    public long? SizeBytes { get; set; }
    public double? SpeedMBps { get; set; }
    public long? DurationMs { get; set; }
    public string? Sha256 { get; set; }
    public string? HashStatus { get; set; }
}

public sealed class PeerRecord
{
    public string DeviceId { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string Ip { get; set; } = "";
    public string? Mac { get; set; }
    public string? Os { get; set; }
    public string? Fingerprint { get; set; }
    public bool Trusted { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>How a device talks to us: another PC with AirBridge, the LocalSend app, Android's built-in Quick Share, or the page of this PC opened in a browser.</summary>
public enum PeerKind { AirBridge, LocalSend, QuickShare, Browser }

/// <summary>A device discovered on the LAN.</summary>
public sealed class Peer
{
    public PeerKind Kind { get; init; }
    /// <summary>Not for AirBridge PCs: mobile, desktop, web, headless or server.</summary>
    public string DeviceType { get; set; } = "";
    public string DeviceId { get; init; } = "";
    public string Name { get; set; } = "";
    public string Os { get; set; } = "";
    public IPAddress Address { get; set; } = IPAddress.None;
    public int Port { get; set; }
    public string LinkDescription { get; set; } = "";
    public string? Mac { get; set; }
    public string Fingerprint { get; set; } = "";
    public DateTime LastSeenUtc { get; set; }
    public DateTime FirstSeenUtc { get; set; }

    /// <summary>Further addresses of the same PC (cable and Wi-Fi at the same time).</summary>
    public IReadOnlyList<IPAddress> OtherAddresses { get; set; } = Array.Empty<IPAddress>();
    /// <summary>False: we see its announcements, but it accepts no connection. Null = not known yet.</summary>
    public bool? Reachable { get; set; }
    /// <summary>It lets no connection in, but connects to this PC when asked.</summary>
    public bool ByCall { get; set; }
    /// <summary>False: it does not receive our announcements. Null = not known (AirBridge before 1.4 does not say).</summary>
    public bool? HearsUs { get; set; }
}

public sealed class AdapterCandidate
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Mac { get; init; } = "";
    public long SpeedBps { get; init; }
    public string LinkText { get; init; } = "";
    public LinkKind Kind { get; init; }
    public bool IsWireless { get; init; }
    public bool LooksVirtual { get; init; }
    public bool HasGateway { get; init; }
    public override string ToString() => $"{Name} ({LinkText})";
}
