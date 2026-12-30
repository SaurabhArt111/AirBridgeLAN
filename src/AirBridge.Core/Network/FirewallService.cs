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

    /// <summary>
    /// Two lasting rules that Setup adds: this exe may receive from the local network. With them AirBridge needs no administrator prompt.
    /// They open nothing by themselves; a port is open only while the app listens on it, that is while Transfer Mode is on.
    /// </summary>
    public const string PermanentGroup = "AirBridge LAN";
    private static readonly string[] PermanentNames = { "AirBridge LAN (TCP)", "AirBridge LAN (UDP)" };
    /// <summary>The networks this PC is directly connected to, whichever they are, and the self-assigned range of a plain cable.</summary>
    public const string LocalOnly = "LocalSubnet,169.254.0.0/255.255.0.0";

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

    // ------------------------------------------------------------------------------------ rules of Setup

    private static bool IsMe(dynamic rule) => string.Equals((string?)rule.ApplicationName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Needs administrator rights. Adding also removes rules that block this app: they beat every "allow".</summary>
    public void SetPermanent(bool on)
    {
        dynamic policy = NewPolicy();
        foreach (var name in PermanentNames)
            for (int i = 0; i < 4; i++) try { policy.Rules.Item(name); policy.Rules.Remove(name); } catch { break; }
        if (!on) return;
        var blocks = new List<string>();
        foreach (dynamic rule in policy.Rules)
            try { if ((int)rule.Action == ActionBlock && (int)rule.Direction == DirIn && IsMe(rule)) blocks.Add((string)rule.Name); } catch { }
        // Rules can only be removed by name, and another program may use the same name: switch ours off instead.
        SetBlockRules(blocks, enabled: false);
        foreach (var (name, proto) in new[] { (PermanentNames[0], ProtoTcp), (PermanentNames[1], ProtoUdp) })
        {
            dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true)!)!;
            rule.Name = name;
            rule.Description = "AirBridge LAN may receive files and find devices in the networks this PC is directly connected to. Added by its Setup.";
            rule.Grouping = PermanentGroup;
            rule.Protocol = proto;
            rule.RemoteAddresses = LocalOnly;
            rule.Direction = DirIn;
            rule.Action = ActionAllow;
            rule.Profiles = ProfilesAll;
            rule.EdgeTraversal = false;
            rule.ApplicationName = Environment.ProcessPath;
            rule.Enabled = true;
            policy.Rules.Add(rule);
        }
    }

    /// <summary>Reading needs no administrator rights. True = other devices can connect to this app as it is.</summary>
    public static bool IsPermanentlyAllowed()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            dynamic policy = NewPolicy();
            if (BlocksEverything(policy)) return false;
            int allowed = 0;
            foreach (dynamic rule in policy.Rules)
                try
                {
                    if (!(bool)rule.Enabled || (int)rule.Direction != DirIn || !IsMe(rule)) continue;
                    if ((int)rule.Action == ActionBlock) return false;
                    if ((string?)rule.Grouping == PermanentGroup) allowed++;
                }
                catch { }
            return allowed >= 2;
        }
        catch { return false; }
    }

    /// <summary>"Block all incoming connections, including those in the list of allowed apps" is on for the current network.</summary>
    public static bool BlocksEverything() { try { return BlocksEverything(NewPolicy()); } catch { return false; } }

    private static bool BlocksEverything(dynamic policy)
    {
        int current = (int)policy.CurrentProfileTypes;
        foreach (int type in new[] { 1, 2, 4 })
            if ((current & type) != 0 && (bool)policy.FirewallEnabled[type] && (bool)policy.BlockAllInboundTraffic[type]) return true;
        return false;
    }

    /// <summary>
    /// Switches rules that block this exe off or on again. Windows creates them when somebody closes its "allow access?" question, and they
    /// win over every rule that allows. Returns how many were changed.
    /// </summary>
    public int SetBlockRules(IReadOnlyCollection<string> names, bool enabled)
    {
        if (names.Count == 0) return 0;
        int n = 0;
        dynamic policy = NewPolicy();
        foreach (dynamic rule in policy.Rules)
            try
            {
                if ((int)rule.Action != ActionBlock || (int)rule.Direction != DirIn || !IsMe(rule) || (bool)rule.Enabled == enabled || !names.Contains((string)rule.Name)) continue;
                rule.Enabled = enabled; n++;
            }
            catch { }
        return n;
    }

    // ------------------------------------------------------------------------------------ rules for one session

    /// <summary>Allow inbound TCP (transfer) and UDP (discovery), plus the ports for phones if wanted - only from the local networks, only to this exe.</summary>
    public List<string> CreateRules(int transferPort, int discoveryPort, int? localSendPort, int? quickSharePort, int? pagePort)
    {
        const string remote = LocalOnly;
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
