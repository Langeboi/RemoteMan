using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace RemoteMan.Core.Integrations.Proxmox;

/// <summary>What to read from Proxmox. Everything is supported; each part can be left out.</summary>
public sealed record ProxmoxInventoryOptions
{
    public bool Interfaces { get; init; } = true;
    /// <summary>Ask the QEMU guest agent of running VMs for their addresses.</summary>
    public bool GuestAgent { get; init; } = true;
    public bool Disks { get; init; } = true;
    public bool HostInterfaces { get; init; } = true;
    public bool IncludeTemplates { get; init; }
    public bool IncludeNotes { get; init; }
}

public sealed record PvePort(string Name, string Type, string? Mac, IReadOnlyList<string> Addresses, bool HasGateway, string? Vrf);

public sealed record PveNode(string Name, bool Online, IReadOnlyList<PvePort> Ports);

public sealed record PveNic(string Name, string? Mac, string? Bridge, string? Vlan, string? Trunks, bool Enabled, IReadOnlyList<string> Addresses);

/// <param name="Size">In MB, as NetBox counts virtual disks.</param>
public sealed record PveDisk(string Name, long Size, string Volume);

public sealed class PveGuest
{
    public required string Name { get; init; }
    public required int VmId { get; init; }
    /// <summary>"qemu" or "lxc".</summary>
    public required string Kind { get; init; }
    public required string Node { get; init; }
    /// <summary>NetBox status: active, paused or offline.</summary>
    public required string Status { get; init; }
    public double VCpus { get; init; }
    /// <summary>In MB.</summary>
    public long Memory { get; init; }
    public bool Template { get; init; }
    public string? Uuid { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<PveNic>? Interfaces { get; init; }
    public IReadOnlyList<PveDisk>? Disks { get; init; }
    /// <summary>The pve_inventory custom field: everything Proxmox says about the guest.</summary>
    public required JsonObject Info { get; init; }
}

/// <param name="Complete">Every node answered and no guest was skipped, so a guest missing here is really gone.</param>
public sealed record PveSnapshot(string Cluster, string Source, IReadOnlyList<PveNode> Nodes, IReadOnlyList<PveGuest> Guests,
    bool Complete, IReadOnlyList<string> Warnings);

/// <summary>Reads a Proxmox cluster's nodes, VMs and containers. Read-only; a port of pve-netbox-sync's discovery.</summary>
public static partial class ProxmoxInventory
{
    public static async Task<PveSnapshot> ReadAsync(IProxmoxApi api, ProxmoxInventoryOptions options, CancellationToken ct = default)
    {
        var status = await api.GetAsync("/cluster/status", ct) as JsonArray ?? [];
        var nodeRows = status.Where(r => S(r?["type"]) == "node").ToList();
        var clusterRow = status.FirstOrDefault(r => S(r?["type"]) == "cluster");
        var local = nodeRows.FirstOrDefault(r => L(r?["local"]) == 1);
        var cluster = clusterRow is not null ? S(clusterRow["name"]) : S(local?["name"] ?? nodeRows.FirstOrDefault()?["name"]);
        if (cluster.Length == 0) throw new ProxmoxApiException("Proxmox didn't say which cluster or node this is.");
        var online = nodeRows.Where(r => L(r?["online"]) == 1 || (clusterRow is null && nodeRows.Count == 1)).Select(r => S(r!["name"])).ToHashSet();
        var nodeNames = nodeRows.Select(r => S(r!["name"])).Where(n => n.Length > 0).OrderBy(n => n, StringComparer.Ordinal).ToList();

        var warnings = new List<string>();
        var complete = nodeNames.All(online.Contains);
        var nodes = new List<PveNode>();
        foreach (var n in nodeNames)
        {
            IReadOnlyList<PvePort> ports = [];
            if (options.HostInterfaces && online.Contains(n))
            {
                try { ports = HostPorts(await api.GetAsync($"/nodes/{Uri.EscapeDataString(n)}/network", ct) as JsonArray ?? []); }
                catch (ProxmoxApiException ex) { warnings.Add($"{n}: network not read ({ex.Message})"); }
            }
            nodes.Add(new PveNode(n, online.Contains(n), ports));
        }

        var resources = await api.GetAsync("/cluster/resources?type=vm", ct) as JsonArray ?? [];
        var ha = new Dictionary<string, JsonNode>();
        try
        {
            foreach (var h in await api.GetAsync("/cluster/ha/resources", ct) as JsonArray ?? [])
                if (h is not null && S(h["sid"]) is { Length: > 0 } sid) ha[sid] = h;
        }
        catch (ProxmoxApiException) { }
        var jobs = new List<JsonNode>();
        try { jobs = (await api.GetAsync("/cluster/backup", ct) as JsonArray ?? []).Where(j => j is not null).OrderBy(j => S(j!["id"])).ToList()!; }
        catch (ProxmoxApiException ex) { warnings.Add($"Backup jobs not read ({ex.Message})"); }

        var source = "pve:" + cluster;
        var guests = new List<PveGuest>();
        foreach (var row in resources.Where(r => r is not null).OrderBy(r => L(r!["vmid"])))
        {
            ct.ThrowIfCancellationRequested();
            var kind = S(row!["type"]);
            if (kind is not ("qemu" or "lxc")) continue;
            var vmid = (int)L(row["vmid"]);
            var node = S(row["node"]);
            var template = L(row["template"]) == 1;
            if (template && !options.IncludeTemplates) continue;
            var state = S(row["status"]);
            if (!online.Contains(node) || state == "unknown")
            {
                complete = false;
                warnings.Add($"{vmid}: its node {node} isn't answering, skipped");
                continue;
            }
            var path = $"/nodes/{Uri.EscapeDataString(node)}/{kind}/{vmid}";
            JsonObject cfg;
            try { cfg = await api.GetAsync(path + "/config?current=1", ct) as JsonObject ?? []; }
            catch (ProxmoxApiException ex)
            {
                complete = false;
                warnings.Add($"{vmid}: config not read ({ex.Message}), skipped");
                continue;
            }
            if (S(cfg["lock"]).Length > 0)
            {
                complete = false;
                warnings.Add($"{vmid}: locked ({S(cfg["lock"])}), skipped this time");
                continue;
            }
            var agent = new List<JsonNode>();
            if (kind == "qemu" && options.GuestAgent && options.Interfaces && state == "running"
                && AgentOn().IsMatch(S(cfg["agent"])))
            {
                try
                {
                    if ((await api.GetAsync(path + "/agent/network-get-interfaces", ct))?["result"] is JsonArray res)
                        agent.AddRange(res.Where(a => a is not null)!);
                }
                catch (ProxmoxApiException) { warnings.Add($"{vmid}: guest agent didn't answer"); }
            }

            var pools = S(row["pool"]) is { Length: > 0 } pool ? new[] { pool } : [];
            var tags = Split().Split(S(cfg["tags"])).Where(t => t.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();
            var info = new JsonObject
            {
                ["source"] = source,
                ["vmid"] = vmid,
                ["kind"] = kind,
                ["node"] = node,
                ["template"] = template,
                ["pools"] = new JsonArray(pools.Select(p => (JsonNode)p).ToArray()),
                ["tags"] = new JsonArray(tags.Select(t => (JsonNode)t).ToArray()),
                ["onboot"] = L(cfg["onboot"]) == 1,
            };
            if (ha.TryGetValue((kind == "qemu" ? "vm:" : "ct:") + vmid, out var h))
            {
                var hj = new JsonObject();
                foreach (var k in new[] { "sid", "group", "state", "max_restart", "max_relocate" })
                    if (h[k] is { } v) hj[k] = v.DeepClone();
                info["ha"] = hj;
            }
            else info["ha"] = new JsonObject();
            info["backups"] = new JsonArray(BackupJobs(jobs, vmid, node, pools).ToArray<JsonNode?>());
            var uuid = Options(S(cfg["smbios1"])).GetValueOrDefault("uuid");
            if (!string.IsNullOrEmpty(uuid)) info["uuid"] = uuid;
            if (options.IncludeNotes) info["notes"] = S(cfg["description"]);

            List<PveNic>? nics = null;
            List<PveDisk>? disks = null;
            if (options.Interfaces)
            {
                nics = Interfaces(cfg, agent).ToList();
                info["interfaces"] = new JsonArray(nics.Select(n => (JsonNode)new JsonObject
                {
                    ["name"] = n.Name, ["mac"] = n.Mac, ["bridge"] = n.Bridge, ["vlan"] = n.Vlan, ["enabled"] = n.Enabled,
                    ["addresses"] = new JsonArray(n.Addresses.Select(a => (JsonNode)a).ToArray()),
                }).ToArray());
            }
            if (options.Disks)
            {
                disks = Disks(cfg).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
                info["disks"] = new JsonArray(disks.Select(d => (JsonNode)new JsonObject { ["name"] = d.Name, ["size"] = d.Size, ["volume"] = d.Volume }).ToArray());
            }

            guests.Add(new PveGuest
            {
                Name = S(row["name"]) is { Length: > 0 } nm ? nm : $"{kind}-{vmid}",
                VmId = vmid,
                Kind = kind,
                Node = node,
                Status = state switch { "running" => "active", "paused" => "paused", _ => "offline" },
                VCpus = D(row["maxcpu"]),
                Memory = (long)Math.Round(D(row["maxmem"]) / (1 << 20)),
                Template = template,
                Uuid = uuid,
                Tags = tags,
                Interfaces = nics,
                Disks = disks,
                Info = info,
            });
        }
        return new PveSnapshot(cluster, source, nodes, guests, complete, warnings);
    }

    // ---- pieces, public for the tests ----

    /// <summary>"virtio=BC:24:11:00:00:01,bridge=vmbr0,tag=20" → its key=value pairs.</summary>
    public static Dictionary<string, string> Options(string raw)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in raw.Split(','))
        {
            var i = item.IndexOf('=');
            if (i > 0) d[item[..i]] = item[(i + 1)..];
        }
        return d;
    }

    public static IEnumerable<PveDisk> Disks(JsonObject cfg)
    {
        foreach (var (k, v) in cfg)
        {
            if (!DiskKey().IsMatch(k)) continue;
            var raw = S(v);
            var o = Options(raw);
            if (o.GetValueOrDefault("media") == "cdrom") continue;
            var m = Size().Match(o.GetValueOrDefault("size") ?? "");
            if (!m.Success) continue;
            var unit = m.Groups[2].Value;
            var size = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * Math.Pow(1024, " KMGTPE".IndexOf(unit.Length > 0 ? unit[0] : ' ') - 2);
            yield return new PveDisk(k, Math.Max(1, (long)Math.Round(size)), raw.Split(',')[0]);
        }
    }

    public static IEnumerable<PveNic> Interfaces(JsonObject cfg, IReadOnlyList<JsonNode> agent)
    {
        foreach (var (k, v) in cfg.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!NicKey().IsMatch(k)) continue;
            var raw = S(v);
            var o = Options(raw);
            var mm = MacIn().Match(raw);
            var mac = mm.Success ? mm.Groups[1].Value.ToUpperInvariant() : null;
            var ips = new HashSet<string>();
            foreach (var src in new[] { o, Options(S(cfg["ipconfig" + k[3..]])) })
                foreach (var key in new[] { "ip", "ip6" })
                    if (src.TryGetValue(key, out var a)) ips.Add(a);
            foreach (var nic in agent)
                if (mac is not null && string.Equals(S(nic["hardware-address"]), mac, StringComparison.OrdinalIgnoreCase)
                    && nic["ip-addresses"] is JsonArray addrs)
                    foreach (var a in addrs)
                        if (a is not null) ips.Add($"{S(a["ip-address"])}/{S(a["prefix"])}");
            var addresses = ips.Select(Address).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToList();
            yield return new PveNic(k, mac, o.GetValueOrDefault("bridge"), o.GetValueOrDefault("tag"), o.GetValueOrDefault("trunks"),
                o.GetValueOrDefault("link_down") != "1", addresses);
        }
    }

    public static IReadOnlyList<PvePort> HostPorts(JsonArray rows)
    {
        var ports = new List<PvePort>();
        foreach (var row in rows)
        {
            if (row is null) continue;
            var kind = S(row["type"]);
            var name = S(row["iface"]);
            var type = kind switch
            {
                "eth" or "OVSPort" => "other",
                "bridge" or "OVSBridge" => "bridge",
                "bond" or "OVSBond" => "lag",
                "vlan" or "OVSIntPort" => "virtual",
                _ => null,
            };
            if (type is null || name.Length == 0 || name == "lo") continue;
            if (type == "other" && row["exists"] is not null && L(row["exists"]) == 0) continue;
            var addresses = new HashSet<string>();
            foreach (var suffix in new[] { "", "6" })
            {
                var addr = S(row["cidr" + suffix]) is { Length: > 0 } c ? c : S(row["address" + suffix]);
                if (addr.Length == 0) continue;
                if (!addr.Contains('/'))
                {
                    var mask = S(row["netmask" + suffix]);
                    if (mask.Length == 0) continue;
                    addr = $"{addr}/{(IPAddress.TryParse(mask, out var m) && m.AddressFamily == AddressFamily.InterNetwork ? PrefixOf(m) : mask)}";
                }
                if (Address(addr) is { } ok) addresses.Add(ok);
            }
            var mac = S(row["hwaddress"]) is { Length: > 0 } hw ? hw : S(row["mac_address"]);
            if (type != "other" || !MacOnly().IsMatch(mac)) mac = "";
            var vrf = S(row["vrf"]) is { Length: > 0 } vr ? vr : S(row["vrf-master"]);
            ports.Add(new PvePort(name, type, mac.Length > 0 ? mac.ToUpperInvariant() : null, addresses.Order(StringComparer.Ordinal).ToList(),
                S(row["gateway"]).Length > 0 || S(row["gateway6"]).Length > 0, vrf.Length > 0 ? vrf : null));
        }
        return ports.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<JsonNode> BackupJobs(List<JsonNode> jobs, int vmid, string node, string[] pools)
    {
        var id = vmid.ToString(CultureInfo.InvariantCulture);
        foreach (var job in jobs)
        {
            if ((job["enabled"] is not null && L(job["enabled"]) == 0) || (S(job["node"]) is { Length: > 0 } jn && jn != node)) continue;
            var listed = Split().Split(S(job["vmid"])).Contains(id);
            var selected = L(job["all"]) == 1 || listed || (S(job["pool"]) is { Length: > 0 } p && pools.Contains(p));
            if (!selected || Split().Split(S(job["exclude"])).Contains(id)) continue;
            var o = new JsonObject();
            foreach (var k in new[] { "id", "storage", "schedule", "mode", "compress" })
                if (job[k] is { } v) o[k] = v.DeepClone();
            yield return o;
        }
    }

    /// <summary>"10.0.0.5/24" normalised, or null for something that isn't a usable address (loopback, link-local…).</summary>
    public static string? Address(string text)
    {
        var i = text.IndexOf('/');
        if (i <= 0 || !IPAddress.TryParse(text[..i], out var ip) || !int.TryParse(text[(i + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var len))
            return null;
        var max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (len < 0 || len > max) return null;
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast) return null;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if ((b[0] == 169 && b[1] == 254) || b[0] >= 224) return null;
        }
        if (ip.IsIPv4MappedToIPv6) return null;
        return $"{ip}/{len}";
    }

    private static int PrefixOf(IPAddress mask)
    {
        var bits = 0;
        foreach (var b in mask.GetAddressBytes()) bits += System.Numerics.BitOperations.PopCount(b);
        return bits;
    }

    internal static string S(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString().Trim('"'),
        _ => "",
    };

    internal static long L(JsonNode? n) => n is JsonValue v
        ? v.TryGetValue<long>(out var l) ? l
        : v.TryGetValue<double>(out var d) ? (long)d
        : long.TryParse(S(n), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0
        : 0;

    internal static double D(JsonNode? n) => n is JsonValue v
        ? v.TryGetValue<double>(out var d) ? d
        : double.TryParse(S(n), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0
        : 0;

    [GeneratedRegex(@"^(?:scsi|ide|sata|virtio|mp)\d+$|^rootfs$")] private static partial Regex DiskKey();
    [GeneratedRegex(@"^net\d+$")] private static partial Regex NicKey();
    [GeneratedRegex(@"^(\d+(?:\.\d+)?)([KMGTPE]?)$")] private static partial Regex Size();
    [GeneratedRegex(@"=([0-9a-fA-F]{2}(?::[0-9a-fA-F]{2}){5})(?:,|$)")] private static partial Regex MacIn();
    [GeneratedRegex(@"^(?i)([a-f0-9]{2}:){5}[a-f0-9]{2}$")] private static partial Regex MacOnly();
    [GeneratedRegex(@"^(enabled=)?1(,|$)")] private static partial Regex AgentOn();
    [GeneratedRegex(@"[,; ]+")] private static partial Regex Split();
}
