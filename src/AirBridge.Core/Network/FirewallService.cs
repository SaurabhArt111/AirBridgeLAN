namespace AirBridge.Core.Network;

/// <summary>
/// Windows Firewall (HNetCfg.FwPolicy2) through late-bound COM - the same objects that the NetFwTypeLib
/// interop assembly wraps, without needing a tlbimp step that "dotnet build" does not support.
/// </summary>
public sealed class FirewallService
{
    public const string Group = "AirBridge LAN (temporary)";
    private const int DirIn = 1, ActionAllow = 1, ActionBlock = 0, ProtoTcp = 6, ProtoUdp = 17;
    private const int ProfilesAll = 0x7FFFFFFF;   // scoped by remote address instead of by profile, so it works
                                                  // even while Windows still labels a direct cable "Public"

    public static string TcpRuleName(int port) => $"AirBridge LAN - TCP {port} (temporary)";
    public static string UdpRuleName(int port) => $"AirBridge LAN - UDP {port} (temporary)";

    private static dynamic NewPolicy() =>
        Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;

    public FirewallSnapshot Snapshot()
    {
        var snap = new FirewallSnapshot();
        string exe = Environment.ProcessPath ?? "";
        dynamic policy = NewPolicy();

        foreach (var (name, type) in new[] { ("Domain", 1), ("Private", 2), ("Public", 4) })
        {
            try { snap.ProfileEnabled[name] = (bool)policy.FirewallEnabled[type]; }
            catch { snap.ProfileEnabled[name] = null; }
        }

        try
        {
            foreach (dynamic rule in policy.Rules)
            {
                try
                {
                    string grouping = (string?)rule.Grouping ?? "";
                    if (grouping == Group) snap.PreExistingAirBridgeRules.Add((string)rule.Name);
                    else if (exe.Length > 0 && (bool)rule.Enabled && (int)rule.Action == ActionBlock &&
                             string.Equals((string?)rule.ApplicationName, exe, StringComparison.OrdinalIgnoreCase))
                        snap.BlockRulesForThisApp.Add((string)rule.Name);
                }
                catch { /* rules with unusual properties - ignore */ }
            }
        }
        catch { }
        return snap;
    }

    /// <summary>Allow inbound TCP (transfer) and UDP (discovery), plus the ports for phones if wanted - only from the given subnets, only to this exe.</summary>
    public List<string> CreateRules(int transferPort, int discoveryPort, int? localSendPort, int? quickSharePort, int? pagePort, IEnumerable<string> remoteSubnets)
    {
        string remote = string.Join(",", remoteSubnets);
        dynamic policy = NewPolicy();
        var created = new List<string>();

        void Add(string name, int proto, int port, string desc)
        {
            dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true)!)!;
            rule.Name = name;
            rule.Description = desc;
            rule.Grouping = Group;
            rule.Protocol = proto;
            rule.LocalPorts = port.ToString();
            rule.RemoteAddresses = remote;
            rule.Direction = DirIn;
            rule.Action = ActionAllow;
            rule.Profiles = ProfilesAll;
            rule.EdgeTraversal = false;
            if (!string.IsNullOrEmpty(Environment.ProcessPath)) rule.ApplicationName = Environment.ProcessPath;
            rule.Enabled = true;
            policy.Rules.Add(rule);
            created.Add(name);
        }

        Add(TcpRuleName(transferPort), ProtoTcp, transferPort, "Temporary: AirBridge LAN file transfer. Removed when Transfer Mode stops.");
        Add(UdpRuleName(discoveryPort), ProtoUdp, discoveryPort, "Temporary: AirBridge LAN peer discovery. Removed when Transfer Mode stops.");
        if (localSendPort is { } phones)
        {
            Add(TcpRuleName(phones), ProtoTcp, phones, "Temporary: files from phones and other LocalSend devices. Removed when Transfer Mode stops.");
            Add(UdpRuleName(phones), ProtoUdp, phones, "Temporary: finding phones and other LocalSend devices. Removed when Transfer Mode stops.");
        }
        if (quickSharePort is { } android)
        {
            Add(TcpRuleName(android), ProtoTcp, android, "Temporary: files from Android phones (Quick Share). Removed when Transfer Mode stops.");
            Add(UdpRuleName(5353), ProtoUdp, 5353, "Temporary: finding Android phones (multicast DNS). Removed when Transfer Mode stops.");
        }
        if (pagePort is { } page)
            Add(TcpRuleName(page), ProtoTcp, page, "Temporary: the page for phones without an app. Removed when Transfer Mode stops.");
        return created;
    }

    /// <summary>Removes the named rules AND anything left in our group by an earlier crash. Returns names removed.</summary>
    public List<string> RemoveRules(IEnumerable<string> knownNames)
    {
        var removed = new List<string>();
        dynamic policy = NewPolicy();

        // What is really there right now (name -> how many rules carry it).
        var present = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (dynamic rule in policy.Rules)
            {
                try
                {
                    string n = (string)rule.Name;
                    // Never touch a rule that is not ours, whatever a (damaged) recovery file says.
                    if (((string?)rule.Grouping ?? "") == Group || n.StartsWith("AirBridge LAN - ", StringComparison.OrdinalIgnoreCase) && knownNames.Contains(n, StringComparer.OrdinalIgnoreCase))
                        present[n] = present.GetValueOrDefault(n) + 1;
                }
                catch { }
            }
        }
        catch { }

        foreach (var (name, count) in present)
        {
            // Rules.Remove(name) deletes ONE rule with that name; repeat for duplicates.
            for (int i = 0; i < count; i++)
            {
                try { policy.Rules.Remove(name); }
                catch { break; }
            }
            removed.Add(name);
        }
        return removed;
    }

    public bool AnyGroupRuleExists()
    {
        try
        {
            dynamic policy = NewPolicy();
            foreach (dynamic rule in policy.Rules)
                if (((string?)rule.Grouping ?? "") == Group) return true;
        }
        catch { }
        return false;
    }
}
