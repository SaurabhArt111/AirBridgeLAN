using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;

namespace AirBridge.Core.Network;

/// <summary>
/// Owns every Windows network change AirBridge makes:
///   snapshot  -> persist recovery.json -> apply (static IP / Private profile / firewall rules) -> revert.
/// The recovery file is written BEFORE the first change and removed only after a fully successful revert,
/// so a crash, kill or power loss at any point leaves enough information to restore the machine.
/// </summary>
public sealed class NetworkStateManager : INetworkState
{
    private const string CimV2 = @"root\cimv2";
    private const string CimStd = @"root\StandardCimv2";

    // Candidate private /24s for a direct cable. 192.168.137.0 is the Windows ICS/Hotspot default; if this PC
    // already uses it (hotspot, VPN, other NIC) we fall through to the next.
    private static readonly string[] CandidateBases = { "192.168.137", "192.168.173", "10.137.137", "172.28.137", "192.168.211" };

    private readonly IAuditSink _audit;
    private readonly FirewallService _firewall;
    private readonly RecoveryStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RecoveryState? Current { get; private set; }
    public ActivationResult? LastActivation { get; private set; }
    public TransferModeState State { get; private set; } = TransferModeState.Default;
    public event Action<TransferModeState>? StateChanged;

    public NetworkStateManager(IAuditSink audit, FirewallService firewall, RecoveryStore store)
    {
        _audit = audit; _firewall = firewall; _store = store;
    }

    private void SetState(TransferModeState s)
    {
        State = s;
        StateChanged?.Invoke(s);
    }

    private void Audit(string action, string summary, string status = "OK", string? before = null, string? after = null) =>
        _audit.Log(new AuditEntry
        {
            Category = AuditCategory.System, Action = action, Summary = summary, Status = status, Before = before, After = after
        });

    // ===================================================================== adapters

    public IReadOnlyList<AdapterCandidate> DetectCandidates() => Detect();

    /// <summary>Reads only, so the unelevated app uses it too.</summary>
    public static IReadOnlyList<AdapterCandidate> Detect() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && LinkInfo.IsUsableType(n) &&
                        n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.Supports(NetworkInterfaceComponent.IPv4))
            .Select(n => new AdapterCandidate
            {
                Id = n.Id, Name = n.Name, Description = n.Description, Mac = LinkInfo.FormatMac(n.GetPhysicalAddress()),
                SpeedBps = n.Speed, LinkText = LinkInfo.Describe(n), Kind = LinkInfo.KindOf(n),
                IsWireless = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211,
                LooksVirtual = LinkInfo.IsLikelyVirtual(n),
                HasGateway = n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                                           && !g.Address.Equals(IPAddress.Any)),
            })
            .OrderBy(c => c.LooksVirtual).ThenBy(c => c.IsWireless).ThenBy(c => c.HasGateway).ThenByDescending(c => c.SpeedBps)
            .ToList();

    // ===================================================================== activate

    public async Task<ActivationResult> ActivateAsync(NetworkActivationOptions opt, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var xlock = await CrossProcessLock.AcquireAsync(AppPaths.StateLockFile, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

            var stale = _store.Load();
            if (stale != null)
            {
                Audit("StaleStateFound", "Unreverted Transfer Mode state found before activation - restoring it first.", "Warning");
                await RevertCoreAsync(stale, "stale state before activation").ConfigureAwait(false);
            }

            SetState(TransferModeState.Applying);

            var candidates = DetectCandidates();
            var chosen = (opt.PreferredAdapterId != null ? candidates.FirstOrDefault(c => c.Id == opt.PreferredAdapterId) : null)
                         ?? candidates.FirstOrDefault(c => !c.LooksVirtual)
                         ?? candidates.FirstOrDefault();
            if (chosen == null)
            {
                SetState(TransferModeState.Default);
                throw new NetworkStateException("No connected Ethernet or Wi-Fi adapter was found. Connect the cable (or join the offline network) and try again.");
            }

            var nic = NetworkInterface.GetAllNetworkInterfaces().First(n => n.Id == chosen.Id);
            var snapshot = await Task.Run(() => CaptureSnapshot(nic), ct).ConfigureAwait(false);
            snapshot.Name = chosen.Name;
            var fwSnap = await Task.Run(_firewall.Snapshot, ct).ConfigureAwait(false);

            var state = new RecoveryState { Phase = "Applying", Adapter = snapshot, Firewall = fwSnap };
            _store.Save(state);              // <- point of no return: from here on a revert is always possible
            Current = state;

            Audit("SnapshotCaptured", $"Pre-flight snapshot of '{snapshot.Name}' saved.", "OK",
                before: $"{snapshot.DescribeIp()}; profile {AdapterSnapshot.CategoryName(snapshot.NetworkCategory)}; " +
                        $"firewall D/P/Pub = {FmtFw(fwSnap)}");
            try
            {
                var result = await Task.Run(() => ApplyCore(state, nic, opt, ct), ct).ConfigureAwait(false);
                state.Phase = "Active";
                _store.Save(state);
                LastActivation = result;
                SetState(TransferModeState.Active);
                return result;
            }
            catch (Exception ex)
            {
                Audit("ActivationFailed", ex.Message, "Error");
                await RevertCoreAsync(state, "activation failed").ConfigureAwait(false);
                if (State != TransferModeState.Default) SetState(TransferModeState.Error);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private ActivationResult ApplyCore(RecoveryState state, NetworkInterface nic, NetworkActivationOptions opt, CancellationToken ct)
    {
        var snap = state.Adapter;
        var warnings = new List<string>();
        using var session = CimSession.Create(null);

        // ---- 1. IP address ---------------------------------------------------------------------------------
        bool hasRealLease = snap.DhcpEnabled && !string.IsNullOrEmpty(snap.DhcpServer) &&
                            snap.IPv4Addresses.Any(a => IPAddress.TryParse(a, out var ip) && !IPv4Util.IsLinkLocal(ip));
        bool hasStatic = !snap.DhcpEnabled && snap.IPv4Addresses.Count > 0;
        // On a plain cable Windows gives itself 169.254.x.x after a while. Both PCs do, so they can talk; nothing has to be changed.
        var selfAssigned = opt.ForceTransferSubnet || hasRealLease || hasStatic ? null : WaitForSelfAssigned(nic.Id, TimeSpan.FromSeconds(40), ct);
        bool needsStatic = opt.ForceTransferSubnet || (!hasRealLease && !hasStatic && selfAssigned == null);

        string ipText, maskText;
        if (needsStatic)
        {
            // Direct cable / offline switch with no DHCP server: Windows would only self-assign 169.254.x.x.
            (ipText, maskText) = ApplyStaticTransferAddress(session, state, nic, opt, ct);
        }
        else if (selfAssigned != null)
        {
            (ipText, maskText) = (selfAssigned.Address.ToString(), selfAssigned.IPv4Mask.ToString());
            Audit("IpKept", $"'{snap.Name}' uses the address Windows gave itself ({ipText}); left unchanged.", "OK", snap.DescribeIp(), snap.DescribeIp());
        }
        else
        {
            ipText = snap.IPv4Addresses[0];
            maskText = snap.SubnetMasks.Count > 0 ? snap.SubnetMasks[0] : "255.255.255.0";
            Audit("IpKept", $"'{snap.Name}' already has a usable address ({ipText}); left unchanged.", "OK", snap.DescribeIp(), snap.DescribeIp());
        }

        // ---- 2. Network category -> Private ------------------------------------------------------------------
        bool changedCategory = false;
        try
        {
            changedCategory = SetCategoryPrivate(session, state, ct);
        }
        catch (Exception ex)
        {
            warnings.Add("Could not switch the network profile to Private (" + ex.Message + "). The firewall rule is profile-independent, so transfers still work.");
            Audit("SetNetworkCategory", ex.Message, "Warning", AdapterSnapshot.CategoryName(snap.NetworkCategory), "Private");
        }

        // ---- 3. Firewall: scoped, temporary allow rules ------------------------------------------------------
        var live = NetworkInterface.GetAllNetworkInterfaces().First(n => n.Id == nic.Id);
        var ua = live.GetIPProperties().UnicastAddresses.First(u => u.Address.ToString() == ipText);
        if (state.Firewall.BlockRulesForThisApp.Count > 0)
        {
            state.DisabledBlockRules.AddRange(state.Firewall.BlockRulesForThisApp.Distinct());
            _store.Save(state);
            int off = _firewall.SetBlockRules(state.DisabledBlockRules, enabled: false);
            Audit("FirewallBlockRulesPaused", $"{off} firewall rule(s) that block AirBridge are switched off while Transfer Mode is on.", "OK", string.Join("; ", state.DisabledBlockRules), "off");
        }
        if (FirewallService.BlocksEverything())
            warnings.Add("Windows Firewall is set to block all incoming connections, so nobody can send to this PC. Switch that off in Windows Security, Firewall & network protection.");
        var rules = _firewall.CreateRules(opt.TransferPort, opt.DiscoveryPort, opt.LocalSendPort, opt.QuickSharePort, opt.PagePort);
        state.CreatedFirewallRules.AddRange(rules);
        _store.Save(state);
        Audit("FirewallRulesCreated",
            $"Allowed inbound TCP {opt.TransferPort} + UDP {opt.DiscoveryPort}{(opt.LocalSendPort is { } ls ? $" + TCP/UDP {ls} (phones)" : "")}{(opt.QuickSharePort is { } qs ? $" + TCP {qs}, UDP 5353 (Quick Share)" : "")}{(opt.PagePort is { } pg ? $" + TCP {pg} (page for phones)" : "")} from the networks this PC is directly connected to, for this app only.",
            "OK", "No AirBridge rules", string.Join("; ", rules));

        return new ActivationResult
        {
            AdapterName = snap.Name, AdapterId = nic.Id, LocalIp = ipText, SubnetMask = maskText,
            SubnetCidr = IPv4Util.Cidr(ua.Address, ua.IPv4Mask), Mac = snap.Mac,
            LinkText = LinkInfo.Describe(live), LinkSpeedBps = live.Speed, Kind = LinkInfo.KindOf(live),
            UsedStaticAddress = state.ChangedIp, ChangedCategory = changedCategory, Warnings = warnings,
        };
    }

    private (string ip, string mask) ApplyStaticTransferAddress(CimSession session, RecoveryState state, NetworkInterface nic,
        NetworkActivationOptions opt, CancellationToken ct)
    {
        var snap = state.Adapter;
        var others = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.Id != nic.Id && n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask != null && !IPv4Util.IsLinkLocal(u.Address))
            .Select(u => (net: IPv4Util.Network(u.Address, u.IPv4Mask), mask: u.IPv4Mask))
            .ToList();

        string? baseNet = CandidateBases.FirstOrDefault(b =>
        {
            var net = IPAddress.Parse(b + ".0");
            var m = IPAddress.Parse("255.255.255.0");
            return !others.Any(o => IPv4Util.Overlaps(net, m, o.net, o.mask));
        });
        if (baseNet == null)
            throw new NetworkStateException("Every private subnet AirBridge could use already exists on this PC (VPN/hotspot?). Disconnect one and retry.");

        // Stable host number per PC (so addresses don't change between sessions), then ARP-probe + DAD for collisions.
        int seed = BitConverter.ToInt32(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(opt.DeviceSeed)), 0) & 0x7FFFFFFF;
        const string mask = "255.255.255.0";

        for (int attempt = 0; attempt < 12; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int host = 10 + (seed + attempt * 17) % 240;                 // 10..249 (.1 is reserved for ICS, .255 broadcast)
            string ip = $"{baseNet}.{host}";
            if (ArpHelper.TryResolveMac(IPAddress.Parse(ip)) != null) continue;   // somebody already answers for this IP

            var cfg = GetConfig(session, snap.InterfaceIndex);
            CheckReturn(session.InvokeMethod(cfg, "EnableStatic", Params(
                ("IPAddress", new[] { ip }, CimType.StringArray), ("SubnetMask", new[] { mask }, CimType.StringArray))), "EnableStatic");
            state.ChangedIp = true; state.AppliedIp = ip; state.AppliedMask = mask;
            _store.Save(state);

            var dad = WaitForAddress(nic.Id, ip, TimeSpan.FromSeconds(10), ct);
            if (dad == DuplicateAddressDetectionState.Duplicate) { Audit("AddressConflict", $"{ip} is already in use on the link; picking another.", "Warning"); continue; }
            if (dad != DuplicateAddressDetectionState.Preferred)
                throw new NetworkStateException($"Windows did not finish assigning {ip} to '{snap.Name}' in time.");

            Audit("StaticIpApplied", $"Assigned {ip}/{mask} to '{snap.Name}' (no DHCP server on this link).", "OK", snap.DescribeIp(), $"Static {ip}/{mask}");
            return (ip, mask);
        }
        throw new NetworkStateException("Could not find a free address on the transfer subnet.");
    }

    private static UnicastIPAddressInformation? WaitForSelfAssigned(string nicId, TimeSpan timeout, CancellationToken ct)
    {
        var end = DateTime.UtcNow + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var u = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == nicId)?.GetIPProperties().UnicastAddresses
                .FirstOrDefault(x => x.Address.AddressFamily == AddressFamily.InterNetwork && x.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred);
            if (u != null) return u;                       // a late DHCP lease is just as good
            if (DateTime.UtcNow >= end) return null;
            Thread.Sleep(500);
        }
    }

    private static DuplicateAddressDetectionState WaitForAddress(string nicId, string ip, TimeSpan timeout, CancellationToken ct)
    {
        var end = DateTime.UtcNow + timeout;
        var last = DuplicateAddressDetectionState.Invalid;
        while (DateTime.UtcNow < end)
        {
            ct.ThrowIfCancellationRequested();
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == nicId);
            var u = nic?.GetIPProperties().UnicastAddresses.FirstOrDefault(x => x.Address.ToString() == ip);
            if (u != null)
            {
                last = u.DuplicateAddressDetectionState;
                if (last is DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Duplicate) return last;
            }
            Thread.Sleep(250);
        }
        return last;
    }

    // -------------------------------------------------------------------------------- network profile

    private bool SetCategoryPrivate(CimSession session, RecoveryState state, CancellationToken ct)
    {
        var snap = state.Adapter;
        // After an IP change Windows re-creates the connection profile; wait for it to (re)appear.
        var profile = WaitForProfile(session, snap.InterfaceIndex, TimeSpan.FromSeconds(12), ct);
        if (profile == null) throw new NetworkStateException("Windows has not created a network profile for the adapter yet.");

        int current = Convert.ToInt32(profile.CimInstanceProperties["NetworkCategory"].Value);
        snap.NetworkCategory ??= current;
        snap.NetworkProfileName ??= profile.CimInstanceProperties["Name"]?.Value as string;
        if (current == 1) { Audit("SetNetworkCategory", "Network profile already Private.", "OK", "Private", "Private"); return false; }
        if (current == 2) { Audit("SetNetworkCategory", "Domain network - left unchanged.", "OK", "Domain", "Domain"); return false; }

        WriteCategory(session, profile, 1);
        state.ChangedCategory = true;
        _store.Save(state);
        Audit("SetNetworkCategory", $"Network profile '{snap.NetworkProfileName}' switched to Private.", "OK",
            AdapterSnapshot.CategoryName(current), "Private");
        return true;
    }

    private static CimInstance? WaitForProfile(CimSession s, int ifIndex, TimeSpan timeout, CancellationToken ct)
    {
        var end = DateTime.UtcNow + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var p = s.QueryInstances(CimStd, "WQL", $"SELECT * FROM MSFT_NetConnectionProfile WHERE InterfaceIndex = {ifIndex}").FirstOrDefault();
            if (p != null || DateTime.UtcNow >= end) return p;
            Thread.Sleep(500);
        }
    }

    private static void WriteCategory(CimSession s, CimInstance profile, int category)
    {
        var prop = profile.CimInstanceProperties["NetworkCategory"];
        prop.Value = prop.CimType switch
        {
            CimType.UInt16 => (object)(ushort)category,
            CimType.SInt32 => category,
            _ => (uint)category,
        };
        s.ModifyInstance(CimStd, profile);
    }

    // ===================================================================== revert

    public async Task RevertAsync(string reason)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var xlock = await CrossProcessLock.AcquireAsync(AppPaths.StateLockFile, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            var state = Current ?? _store.Load();
            if (state == null)
            {
                if (State != TransferModeState.Default) SetState(TransferModeState.Default);
                return;
            }
            await RevertCoreAsync(state, reason).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task RevertCoreAsync(RecoveryState state, string reason)
    {
        Current = state;
        SetState(TransferModeState.Reverting);
        var errors = new List<string>();
        await Task.Run(() =>
        {
            var snap = state.Adapter;

            // 1) Firewall first: stop accepting inbound traffic before anything else.
            try
            {
                var names = state.CreatedFirewallRules.Concat(state.Firewall.PreExistingAirBridgeRules).Distinct().ToList();
                var removed = _firewall.RemoveRules(names);
                _firewall.SetBlockRules(state.DisabledBlockRules, enabled: true);
                if (_firewall.AnyGroupRuleExists()) throw new NetworkStateException("Some AirBridge firewall rules are still present.");
                Audit("FirewallRulesRemoved", $"Removed {removed.Count} temporary firewall rule(s).", "OK", string.Join("; ", removed), "No AirBridge rules");
            }
            catch (Exception ex) { errors.Add("firewall: " + ex.Message); Audit("FirewallRulesRemoved", ex.Message, "Error"); }

            using var session = CimSession.Create(null);

            // 2) IP configuration
            if (state.ChangedIp)
            {
                try
                {
                    RestoreIp(session, snap);
                    Audit("IpRestored", $"'{snap.Name}' restored to its original configuration.", "OK", $"Static {state.AppliedIp}/{state.AppliedMask}", snap.DescribeIp());
                }
                catch (Exception ex) { errors.Add("ip: " + ex.Message); Audit("IpRestored", ex.Message, "Error", null, snap.DescribeIp()); }
            }

            // 3) Network category
            if (state.ChangedCategory)
            {
                try
                {
                    var profile = WaitForProfile(session, snap.InterfaceIndex, TimeSpan.FromSeconds(12), CancellationToken.None);
                    if (profile == null) Audit("NetworkCategoryRestored", "No network profile present anymore (it was re-created by Windows with its default).", "OK");
                    else
                    {
                        int original = snap.NetworkCategory ?? 0;
                        if (Convert.ToInt32(profile.CimInstanceProperties["NetworkCategory"].Value) != original) WriteCategory(session, profile, original);
                        Audit("NetworkCategoryRestored", $"Network profile restored to {AdapterSnapshot.CategoryName(original)}.", "OK", "Private", AdapterSnapshot.CategoryName(original));
                    }
                }
                catch (Exception ex) { errors.Add("category: " + ex.Message); Audit("NetworkCategoryRestored", ex.Message, "Error"); }
            }
        }).ConfigureAwait(false);

        if (errors.Count == 0)
        {
            _store.Delete();
            Current = null;
            Audit("Reverted", $"All Windows network changes reverted ({reason}).", "OK");
            SetState(TransferModeState.Default);
        }
        else
        {
            // Keep the file: the next start will try again.
            state.Phase = "RevertFailed";
            _store.Save(state);
            Audit("RevertIncomplete", "Some changes could not be reverted: " + string.Join(" | ", errors), "Error");
            SetState(TransferModeState.Error);
            throw new NetworkStateException("Could not fully restore defaults: " + string.Join("; ", errors));
        }
    }

    private static void RestoreIp(CimSession session, AdapterSnapshot snap)
    {
        var cfg = GetConfig(session, snap.InterfaceIndex);
        if (snap.DhcpEnabled)
        {
            CheckReturn(session.InvokeMethod(cfg, "EnableDHCP", new CimMethodParametersCollection()), "EnableDHCP");
            cfg = GetConfig(session, snap.InterfaceIndex);
            // DNS back to "automatic" unless the user had static DNS servers on top of DHCP.
            SetDns(session, cfg, snap.StaticDnsServers.Count > 0 ? snap.StaticDnsServers.ToArray() : null);
        }
        else
        {
            CheckReturn(session.InvokeMethod(cfg, "EnableStatic", Params(
                ("IPAddress", snap.IPv4Addresses.ToArray(), CimType.StringArray),
                ("SubnetMask", snap.SubnetMasks.ToArray(), CimType.StringArray))), "EnableStatic");
            cfg = GetConfig(session, snap.InterfaceIndex);
            if (snap.Gateways.Count > 0)
                CheckReturn(session.InvokeMethod(cfg, "SetGateways", Params(
                    ("DefaultIPGateway", snap.Gateways.ToArray(), CimType.StringArray),
                    ("GatewayCostMetric", snap.Gateways.Select(_ => (ushort)1).ToArray(), CimType.UInt16Array))), "SetGateways");
            SetDns(session, cfg, snap.StaticDnsServers.Count > 0 ? snap.StaticDnsServers.ToArray() : null);
        }
    }

    private static void SetDns(CimSession s, CimInstance cfg, string[]? servers)
    {
        var p = new CimMethodParametersCollection
        {
            servers == null
                ? CimMethodParameter.Create("DNSServerSearchOrder", null, CimType.StringArray, CimFlags.NullValue)
                : CimMethodParameter.Create("DNSServerSearchOrder", servers, CimType.StringArray, CimFlags.None)
        };
        CheckReturn(s.InvokeMethod(cfg, "SetDNSServerSearchOrder", p), "SetDNSServerSearchOrder");
    }

    // ===================================================================== snapshot

    private AdapterSnapshot CaptureSnapshot(NetworkInterface nic)
    {
        int idx = nic.GetIPProperties().GetIPv4Properties().Index;
        using var session = CimSession.Create(null);
        var cfg = GetConfig(session, idx);

        var snap = new AdapterSnapshot
        {
            Name = nic.Name, Description = nic.Description, InterfaceGuid = nic.Id, InterfaceIndex = idx,
            Mac = LinkInfo.FormatMac(nic.GetPhysicalAddress()), LinkSpeedBps = nic.Speed,
            DhcpEnabled = cfg.CimInstanceProperties["DHCPEnabled"].Value is true,
            DhcpServer = cfg.CimInstanceProperties["DHCPServer"].Value as string,
        };

        var allIps = (cfg.CimInstanceProperties["IPAddress"].Value as string[]) ?? Array.Empty<string>();
        var allMasks = (cfg.CimInstanceProperties["IPSubnet"].Value as string[]) ?? Array.Empty<string>();
        for (int i = 0; i < allIps.Length; i++)
        {
            if (IPAddress.TryParse(allIps[i], out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            {
                snap.IPv4Addresses.Add(allIps[i]);
                snap.SubnetMasks.Add(i < allMasks.Length ? allMasks[i] : "255.255.255.0");
            }
        }
        snap.Gateways.AddRange(((cfg.CimInstanceProperties["DefaultIPGateway"].Value as string[]) ?? Array.Empty<string>())
            .Where(g => IPAddress.TryParse(g, out var a) && a.AddressFamily == AddressFamily.InterNetwork));
        snap.EffectiveDnsServers.AddRange((cfg.CimInstanceProperties["DNSServerSearchOrder"].Value as string[]) ?? Array.Empty<string>());
        snap.StaticDnsServers.AddRange(ReadStaticDns(nic.Id));

        var profile = session.QueryInstances(CimStd, "WQL", $"SELECT * FROM MSFT_NetConnectionProfile WHERE InterfaceIndex = {idx}").FirstOrDefault();
        if (profile != null)
        {
            snap.NetworkCategory = Convert.ToInt32(profile.CimInstanceProperties["NetworkCategory"].Value);
            snap.NetworkProfileName = profile.CimInstanceProperties["Name"]?.Value as string;
        }
        return snap;
    }

    /// <summary>The registry's NameServer value is non-empty ONLY for statically configured DNS - exactly what we must restore.</summary>
    private static IEnumerable<string> ReadStaticDns(string interfaceGuid)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return Array.Empty<string>();
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{interfaceGuid}");
            string v = key?.GetValue("NameServer") as string ?? "";
            return v.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    // ===================================================================== CIM helpers

    private static CimInstance GetConfig(CimSession s, int ifIndex) =>
        s.QueryInstances(CimV2, "WQL", $"SELECT * FROM Win32_NetworkAdapterConfiguration WHERE InterfaceIndex = {ifIndex}").FirstOrDefault()
        ?? throw new NetworkStateException($"Windows reports no IP configuration for interface #{ifIndex} (adapter unplugged or disabled?).");

    private static CimMethodParametersCollection Params(params (string name, object value, CimType type)[] p)
    {
        var c = new CimMethodParametersCollection();
        foreach (var (n, v, t) in p) c.Add(CimMethodParameter.Create(n, v, t, CimFlags.None));
        return c;
    }

    private static void CheckReturn(CimMethodResult r, string method)
    {
        uint rv = Convert.ToUInt32(r.ReturnValue?.Value ?? 0u);
        if (rv is 0 or 1) return;   // 1 = success, reboot suggested
        string text = rv switch
        {
            64 => "method not supported", 65 => "unknown failure", 66 => "invalid subnet mask", 67 => "error processing a configuration instance",
            68 => "invalid input parameter", 69 => "more than five gateways", 70 => "invalid IP address", 71 => "invalid gateway address",
            72 => "registry access error", 77 => "invalid domain name", 78 => "invalid host name", 79 => "no primary/secondary WINS server",
            84 => "IP not enabled on the adapter", 91 => "access denied (run as administrator)", 96 => "DHCP lease could not be released/renewed",
            97 => "DHCP not enabled on the adapter", _ => "see Win32_NetworkAdapterConfiguration return codes",
        };
        throw new NetworkStateException($"{method} failed: WMI return code {rv} ({text}).");
    }

    private static string FmtFw(FirewallSnapshot f) =>
        string.Join("/", new[] { "Domain", "Private", "Public" }.Select(k => f.ProfileEnabled.TryGetValue(k, out var v) && v.HasValue ? (v.Value ? "on" : "off") : "?"));
}
