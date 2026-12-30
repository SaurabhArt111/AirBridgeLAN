using System.Text.Json;

namespace AirBridge.Core.Network;

public sealed class NetworkStateException : Exception
{
    public NetworkStateException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Exact pre-change state of the adapter that Transfer Mode touches.</summary>
public sealed class AdapterSnapshot
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>NetworkInterface.Id, e.g. "{3F2A...}" - also the Tcpip\Parameters\Interfaces registry key.</summary>
    public string InterfaceGuid { get; set; } = "";
    public int InterfaceIndex { get; set; }
    public string Mac { get; set; } = "";
    public long LinkSpeedBps { get; set; }

    public bool DhcpEnabled { get; set; }
    public string? DhcpServer { get; set; }
    public List<string> IPv4Addresses { get; set; } = new();
    public List<string> SubnetMasks { get; set; } = new();
    public List<string> Gateways { get; set; } = new();
    /// <summary>DNS servers that were configured STATICALLY (empty = automatic / from DHCP).</summary>
    public List<string> StaticDnsServers { get; set; } = new();
    public List<string> EffectiveDnsServers { get; set; } = new();

    /// <summary>0 = Public, 1 = Private, 2 = DomainAuthenticated; null when Windows had no profile yet.</summary>
    public int? NetworkCategory { get; set; }
    public string? NetworkProfileName { get; set; }

    public string DescribeIp() => DhcpEnabled
        ? $"DHCP ({(IPv4Addresses.Count > 0 ? string.Join(", ", IPv4Addresses) : "no address")})"
        : $"Static {string.Join(", ", IPv4Addresses.Zip(SubnetMasks, (a, m) => $"{a}/{m}"))}"
          + (Gateways.Count > 0 ? $" gw {string.Join(", ", Gateways)}" : "")
          + (StaticDnsServers.Count > 0 ? $" dns {string.Join(", ", StaticDnsServers)}" : "");

    public static string CategoryName(int? c) => c switch
    {
        0 => "Public", 1 => "Private", 2 => "Domain", _ => "Unidentified"
    };
}

public sealed class FirewallSnapshot
{
    /// <summary>Domain/Private/Public firewall on-off state (informational - the firewall is never disabled).</summary>
    public Dictionary<string, bool?> ProfileEnabled { get; set; } = new();
    /// <summary>Leftover AirBridge rules found before activation (from a crash) - removed on revert.</summary>
    public List<string> PreExistingAirBridgeRules { get; set; } = new();
    /// <summary>Enabled BLOCK rules that target this exe (a "Cancel" click on the first-run Windows prompt creates one).</summary>
    public List<string> BlockRulesForThisApp { get; set; } = new();
}

/// <summary>Persisted to recovery.json BEFORE any change is made; deleted only after a successful revert.</summary>
public sealed class RecoveryState
{
    public int Version { get; set; } = 1;
    /// <summary>"Applying" | "Active" | "RevertFailed"</summary>
    public string Phase { get; set; } = "Applying";
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public int OwnerPid { get; set; } = Environment.ProcessId;
    public AdapterSnapshot Adapter { get; set; } = new();
    public FirewallSnapshot Firewall { get; set; } = new();

    public bool ChangedIp { get; set; }
    public bool ChangedCategory { get; set; }
    public string? AppliedIp { get; set; }
    public string? AppliedMask { get; set; }
    public List<string> CreatedFirewallRules { get; set; } = new();
    /// <summary>Rules blocking this exe that were switched off for the session.</summary>
    public List<string> DisabledBlockRules { get; set; } = new();
}

public sealed class NetworkActivationOptions
{
    public string? PreferredAdapterId { get; init; }
    public int TransferPort { get; init; } = 45600;
    public int DiscoveryPort { get; init; } = 45601;
    /// <summary>TCP and UDP port for phones (LocalSend protocol); null = keep it closed.</summary>
    public int? LocalSendPort { get; init; }
    /// <summary>TCP port for Android's Quick Share (also opens multicast DNS, UDP 5353); null = keep it closed.</summary>
    public int? QuickSharePort { get; init; }
    /// <summary>TCP port of the page for phones without an app; null = keep it closed.</summary>
    public int? PagePort { get; init; }
    public bool ForceTransferSubnet { get; init; }
    public string DeviceSeed { get; init; } = Environment.MachineName;

    /// <summary>The helper runs elevated and does not trust its caller: anything outside these limits is refused.</summary>
    public void Validate()
    {
        static bool Port(int p) => p is >= 1024 and <= 65535;
        if (!Port(TransferPort) || !Port(DiscoveryPort) || LocalSendPort is { } l && !Port(l) ||
            QuickSharePort is { } q && !Port(q) || PagePort is { } w && !Port(w)) throw new NetworkStateException("Ports must be between 1024 and 65535.");
        if (PreferredAdapterId is { Length: > 64 } || DeviceSeed is not { Length: > 0 and <= 64 }) throw new NetworkStateException("Invalid request.");
    }
}

public sealed class ActivationResult
{
    public string AdapterName { get; init; } = "";
    public string AdapterId { get; init; } = "";
    public string LocalIp { get; init; } = "";
    public string SubnetMask { get; init; } = "";
    public string SubnetCidr { get; init; } = "";
    public string Mac { get; init; } = "";
    public string LinkText { get; init; } = "";
    public long LinkSpeedBps { get; init; }
    public LinkKind Kind { get; init; }
    public bool UsedStaticAddress { get; init; }
    public bool ChangedCategory { get; init; }
    public List<string> Warnings { get; init; } = new();
}

/// <summary>Atomic JSON persistence of the recovery state.</summary>
public sealed class RecoveryStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public void Save(RecoveryState state)
    {
        AppPaths.EnsureMachineDir();
        string tmp = AppPaths.RecoveryFile + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, state, Json);
            fs.Flush(flushToDisk: true);           // survive power loss
        }
        File.Move(tmp, AppPaths.RecoveryFile, overwrite: true);
    }

    // Left behind by AirBridge 1.0/1.1 (only the elevated helper can see it).
    private static string LegacyFile => Path.Combine(AppPaths.LegacyDir, "recovery.json");

    public RecoveryState? Load() => Read(AppPaths.RecoveryFile, setAsideIfBroken: true) ?? Read(LegacyFile, setAsideIfBroken: false);

    private static RecoveryState? Read(string file, bool setAsideIfBroken)
    {
        for (int attempt = 0; ; attempt++)
        try
        {
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<RecoveryState>(File.ReadAllText(file));
        }
        catch (IOException) when (attempt < 5) { Thread.Sleep(40); }        // being replaced by the other process right now
        catch (JsonException)
        {
            if (setAsideIfBroken) try { File.Move(file, file + ".corrupt", overwrite: true); } catch { }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Delete()
    {
        foreach (var f in new[] { AppPaths.RecoveryFile, LegacyFile })
            try { File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
