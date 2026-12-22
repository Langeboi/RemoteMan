using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using RemoteMan.Core.Integrations.Proxmox;

namespace RemoteMan.Core.Integrations.NetBox;

/// <summary>Where Proxmox goes in NetBox and which extras to write. Everything is supported; each extra can be off.</summary>
public sealed record NetBoxSyncOptions
{
    /// <summary>Site for the cluster and the Proxmox hosts. Required.</summary>
    public long SiteId { get; init; }
    /// <summary>An existing NetBox cluster to use; null makes (or finds) one named like the Proxmox cluster.</summary>
    public long? ClusterId { get; init; }
    /// <summary>IP and MAC addresses on interfaces, and primary IPs.</summary>
    public bool Addresses { get; init; } = true;
    /// <summary>A prefix for each new address's network, scoped to the site.</summary>
    public bool Prefixes { get; init; }
    /// <summary>Proxmox tags as NetBox tags (pve-…).</summary>
    public bool Tags { get; init; } = true;
}

/// <summary>
/// Works out what to change in NetBox so it matches Proxmox: the cluster, a device per Proxmox host with its
/// interfaces, and a VM per guest with disks, interfaces and addresses. Never deletes. A VM that's gone from Proxmox,
/// a hand-made object RemoteMan adopts by name, and anything else uncertain get the remoteman-review tag.
/// A C# port of pve-netbox-sync's reconcile step.
/// </summary>
public static class NetBoxSync
{
    public const string Cluster = "virtualization/clusters";
    public const string ClusterType = "virtualization/cluster-types";
    public const string Vm = "virtualization/virtual-machines";
    public const string VmNic = "virtualization/interfaces";
    public const string Disk = "virtualization/virtual-disks";
    public const string Device = "dcim/devices";
    public const string Port = "dcim/interfaces";
    public const string Mac = "dcim/mac-addresses";
    public const string Manufacturer = "dcim/manufacturers";
    public const string DeviceType = "dcim/device-types";
    public const string Role = "dcim/device-roles";
    public const string Ip = "ipam/ip-addresses";
    public const string Prefix = "ipam/prefixes";
    public const string Tag = "extras/tags";

    public const string ReviewTag = "remoteman-review";
    public const string OwnTag = "remoteman";
    /// <summary>Slug prefix of the tags the sync owns on VMs (kind and Proxmox tags); others are left as they are.</summary>
    public const string PveTagPrefix = "pve-";

    private static Dictionary<string, string> Q(params (string Key, object Value)[] q) =>
        q.ToDictionary(x => x.Key, x => Convert.ToString(x.Value, System.Globalization.CultureInfo.InvariantCulture)!);

    private sealed class Ctx(INetBoxApi api, NetBoxSyncOptions o, PveSnapshot pve, CancellationToken ct)
    {
        public INetBoxApi Api { get; } = api;
        public NetBoxSyncOptions O { get; } = o;
        public PveSnapshot Pve { get; } = pve;
        public CancellationToken Ct { get; } = ct;
        public NetBoxPlan Plan { get; } = new();
        public Dictionary<string, object> Tags { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, object> Named { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> SeenAddresses { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Prefixes { get; } = new(StringComparer.Ordinal);
    }

    public static async Task<NetBoxPlan> PlanAsync(INetBoxApi api, PveSnapshot pve, NetBoxSyncOptions options, CancellationToken ct = default)
    {
        if (options.SiteId <= 0) throw new NetBoxApiException("Pick a site in NetBox settings: the Proxmox hosts and cluster go there.");
        var c = new Ctx(api, options, pve, ct);
        try { await api.GetAsync("dcim/sites", options.SiteId, ct); }
        catch (NetBoxApiException ex) when (ex.Status == 404) { throw new NetBoxApiException("The site picked in NetBox settings no longer exists. Pick another."); }

        if (!(await api.RowsAsync("extras/custom-fields", Q(("name", NetBoxClient.InventoryField)), ct)).Any(f => (string?)f["name"] == NetBoxClient.InventoryField))
            throw new NetBoxApiException($"NetBox doesn't have the {NetBoxClient.InventoryField} custom field yet. Press Test connection, then Create fields.");

        var cluster = await ClusterAsync(c);
        var hosts = await HostsAsync(c, cluster);
        await HostPortsAsync(c, hosts);
        await GuestsAsync(c, cluster, hosts);
        return c.Plan;
    }

    // ---- catalog: tags, types, roles ----

    private static async Task<object> TagAsync(Ctx c, string slug, string name, string color, string? description = null)
    {
        if (c.Tags.TryGetValue(slug, out var known)) return known;
        var rows = await c.Api.RowsAsync(Tag, Q(("slug", slug)), c.Ct);
        object id = rows.FirstOrDefault(r => (string?)r["slug"] == slug) is { } row
            ? row["id"]!.GetValue<long>()
            : c.Plan.Put(Tag, name, null, new() { ["name"] = name, ["slug"] = slug, ["color"] = color, ["description"] = description ?? "" });
        return c.Tags[slug] = id;
    }

    private static Task<object> ReviewAsync(Ctx c) =>
        TagAsync(c, ReviewTag, "RemoteMan: review", "ff9800", "RemoteMan wasn't sure about this. Check it, then remove the tag.");

    /// <summary>Finds a catalog object by name (or model) or plans it, never changing one that exists.</summary>
    private static async Task<object> NamedAsync(Ctx c, string path, string name, Dictionary<string, object?> extra, object? manufacturer = null)
    {
        var key = $"{path}|{name}|{manufacturer}";
        if (c.Named.TryGetValue(key, out var known)) return known;
        var field = path == DeviceType ? "model" : "name";
        var q = Q((field, name));
        if (manufacturer is long m) q["manufacturer_id"] = m.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var rows = manufacturer is NetBoxRef ? [] : await c.Api.RowsAsync(path, q, c.Ct);
        var match = rows.FirstOrDefault(r => string.Equals((string?)r[field], name, StringComparison.OrdinalIgnoreCase));
        object id;
        if (match is not null) id = match["id"]!.GetValue<long>();
        else
        {
            var fields = new Dictionary<string, object?> { [field] = name, ["slug"] = Slug(name) };
            foreach (var (k, v) in extra) fields[k] = v;
            if (manufacturer is not null) fields["manufacturer"] = manufacturer;
            id = c.Plan.Put(path, name, null, fields);
        }
        return c.Named[key] = id;
    }

    public static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormKD).ToLowerInvariant())
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (ch < 128 && sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        var s = sb.ToString().Trim('-');
        if (s.Length == 0 || s.Length > 90)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..10].ToLowerInvariant();
            s = (s.Length > 78 ? s[..78] : s.Length == 0 ? "pve" : s) + "-" + hash;
        }
        return s;
    }

    // ---- cluster and hosts ----

    private static async Task<object> ClusterAsync(Ctx c)
    {
        if (c.O.ClusterId is { } id)
        {
            try { await c.Api.GetAsync(Cluster, id, c.Ct); return id; }
            catch (NetBoxApiException ex) when (ex.Status == 404) { throw new NetBoxApiException("The Proxmox cluster picked in NetBox settings no longer exists. Pick another, or none to make one."); }
        }
        var name = c.Pve.Cluster;
        var rows = (await c.Api.RowsAsync(Cluster, Q(("name", name)), c.Ct)).Where(r => string.Equals((string?)r["name"], name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rows.Count > 1) throw new NetBoxApiException($"NetBox has more than one cluster named {name}. Pick the right one in NetBox settings.");
        if (rows.Count == 1) return rows[0]["id"]!.GetValue<long>();
        var type = await NamedAsync(c, ClusterType, "Proxmox VE", []);
        return c.Plan.Put(Cluster, name, null, new()
        {
            ["name"] = name, ["type"] = type, ["status"] = "active", ["scope_type"] = "dcim.site", ["scope_id"] = c.O.SiteId,
            ["tags"] = new List<object?> { Ref(await TagAsync(c, OwnTag, "RemoteMan", "2196f3", "Made by RemoteMan")) },
        });
    }

    private static Dictionary<string, object?> Ref(object id) => new() { ["id"] = id };

    /// <summary>The device for each Proxmox host: (id, whether it's in the cluster, its current row).</summary>
    private static async Task<Dictionary<string, (object Id, bool InCluster, JsonNode? Row)>> HostsAsync(Ctx c, object cluster)
    {
        var hosts = new Dictionary<string, (object, bool, JsonNode?)>(StringComparer.Ordinal);
        foreach (var node in c.Pve.Nodes)
        {
            var label = node.Name;
            var rows = (await c.Api.RowsAsync(Device, Q(("name", node.Name), ("site_id", c.O.SiteId)), c.Ct))
                .Where(r => string.Equals((string?)r["name"], node.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var status = node.Online ? "active" : "offline";
            if (rows.Count > 1)
            {
                c.Plan.Warnings.Add($"{label}: more than one device with that name at the site, left alone");
                continue;
            }
            if (rows.Count == 1)
            {
                var old = rows[0];
                var theirs = NetBoxPlan.IdOf(old["cluster"]);
                if (theirs is not null && !(cluster is long cl && cl == theirs))
                {
                    c.Plan.Warnings.Add($"{label}: the device is in another cluster, so RemoteMan left it there");
                    hosts[node.Name] = (old["id"]!.GetValue<long>(), false, old);
                    continue;
                }
                hosts[node.Name] = (c.Plan.Put(Device, label, old, new() { ["cluster"] = cluster, ["status"] = status }), true, old);
                continue;
            }
            var manufacturer = await NamedAsync(c, Manufacturer, "Generic", []);
            var type = await NamedAsync(c, DeviceType, "Proxmox VE host", [], manufacturer);
            var role = await NamedAsync(c, Role, "Hypervisor", new() { ["color"] = "607d8b", ["vm_role"] = false });
            var id = c.Plan.Put(Device, label, null, new()
            {
                ["name"] = node.Name, ["site"] = c.O.SiteId, ["cluster"] = cluster, ["status"] = status,
                ["device_type"] = type, ["role"] = role,
                ["tags"] = new List<object?> { Ref(await TagAsync(c, OwnTag, "RemoteMan", "2196f3", "Made by RemoteMan")) },
            });
            hosts[node.Name] = (id, true, null);
        }
        return hosts;
    }

    private static async Task HostPortsAsync(Ctx c, Dictionary<string, (object Id, bool InCluster, JsonNode? Row)> hosts)
    {
        foreach (var node in c.Pve.Nodes)
        {
            if (node.Ports.Count == 0 || !hosts.TryGetValue(node.Name, out var host)) continue;
            var rows = host.Id is long dev ? await c.Api.RowsAsync(Port, Q(("device_id", dev)), c.Ct) : [];
            object? primary4 = null, primary6 = null;
            foreach (var port in node.Ports)
            {
                var label = $"{node.Name}/{port.Name}";
                var old = rows.FirstOrDefault(r => (string?)r["name"] == port.Name);
                var id = old is not null ? old["id"]!.GetValue<long>()
                    : c.Plan.Put(Port, label, null, new() { ["device"] = host.Id, ["name"] = port.Name, ["type"] = port.Type });
                if (!c.O.Addresses) continue;
                if (port.Vrf is not null || (old?["vrf"] is JsonObject))
                {
                    c.Plan.Warnings.Add($"{label}: in a VRF, addresses left alone");
                    continue;
                }
                // A port someone made by hand keeps its own MAC.
                if (port.Mac is { } mac && old is null) await MacAsync(c, mac, id, old, "dcim.interface", Port, label);
                foreach (var addr in port.Addresses)
                {
                    var ip = await AddressAsync(c, addr, id, "dcim.interface", label);
                    if (ip is null || !port.HasGateway) continue;
                    if (IsV4(addr)) primary4 ??= ip; else primary6 ??= ip;
                }
            }
            await PrimaryAsync(c, Device, node.Name, host.Id, host.Row, primary4, primary6);
        }
    }

    // ---- guests ----

    private static async Task GuestsAsync(Ctx c, object cluster, Dictionary<string, (object Id, bool InCluster, JsonNode? Row)> hosts)
    {
        var rows = cluster is long cl ? await c.Api.RowsAsync(Vm, Q(("cluster_id", cl)), c.Ct) : [];
        var managed = new Dictionary<int, JsonNode>();
        var byName = new Dictionary<string, List<JsonNode>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            byName.TryAdd((string?)r["name"] ?? "", []);
            byName[(string?)r["name"] ?? ""].Add(r);
            var inv = r["custom_fields"]?[NetBoxClient.InventoryField];
            if ((string?)inv?["source"] == c.Pve.Source && inv?["vmid"] is JsonValue v && v.TryGetValue<int>(out var vmid))
            {
                if (managed.ContainsKey(vmid)) c.Plan.Warnings.Add($"Two NetBox VMs claim Proxmox VM {vmid}; using the first");
                else managed[vmid] = r;
            }
        }

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var adopted = new HashSet<long>();
        foreach (var g in c.Pve.Guests)
        {
            var label = $"{g.VmId} {g.Name}";
            var review = new List<string>();
            managed.Remove(g.VmId, out var old);
            if (old is null && byName.TryGetValue(g.Name, out var same) && same.Count == 1
                && !IsManagedRow(same[0])
                && adopted.Add(same[0]["id"]!.GetValue<long>()))
            {
                old = same[0];
                review.Add("matched by name to a VM that was already in NetBox");
            }
            var name = g.Name;
            var taken = byName.TryGetValue(name, out var holders) && holders.Any(h => old is null || NetBoxPlan.IdOf(h) != NetBoxPlan.IdOf(old));
            if (taken || !usedNames.Add(name))
            {
                name = $"{g.Name} ({g.VmId})";
                usedNames.Add(name);
                c.Plan.Warnings.Add($"{label}: another VM in the cluster has that name, so it's called {name} in NetBox");
            }
            var prev = old?["custom_fields"]?[NetBoxClient.InventoryField];
            if (prev is not null && (string?)prev["kind"] is { } pk && pk != g.Kind)
                review.Add($"Proxmox VM {g.VmId} changed from {pk} to {g.Kind}; the id may have been reused");
            if (prev is not null && (string?)prev["uuid"] is { Length: > 0 } pu && g.Uuid is { } gu && !string.Equals(pu, gu, StringComparison.OrdinalIgnoreCase))
                review.Add($"Proxmox VM {g.VmId} has a new UUID; the id may have been reused");

            var fields = new Dictionary<string, object?>
            {
                ["name"] = name, ["status"] = g.Status, ["vcpus"] = g.VCpus, ["memory"] = g.Memory,
                ["cluster"] = cluster, ["site"] = c.O.SiteId,
                ["custom_fields"] = new Dictionary<string, object?> { [NetBoxClient.InventoryField] = g.Info },
            };
            if (hosts.TryGetValue(g.Node, out var host) && host.InCluster) fields["device"] = host.Id;
            var tags = await TagsForAsync(c, old, g, review.Count > 0);
            if (tags is not null) fields["tags"] = tags;
            foreach (var why in review) c.Plan.Warnings.Add($"{label}: {why}. Tagged for review.");

            var vm = c.Plan.Put(Vm, label, old, fields);
            c.Plan.Guests[g.VmId] = vm;
            await GuestChildrenAsync(c, g, vm, old, label);
        }

        // Gone from Proxmox: never deleted, only tagged so someone can decide.
        if (!c.Pve.Complete || c.Pve.Guests.Count == 0)
        {
            if (managed.Count > 0) c.Plan.Warnings.Add("Some Proxmox nodes or guests didn't answer, so VMs missing from this read weren't flagged");
            return;
        }
        foreach (var (vmid, row) in managed)
        {
            var label = $"{vmid} {(string?)row["name"]}";
            var have = (row["tags"] as JsonArray ?? []).Select(t => (string?)t?["slug"]).ToList();
            if (have.Contains(ReviewTag)) continue;
            var review = await ReviewAsync(c);
            var keep = (row["tags"] as JsonArray ?? []).Select(NetBoxPlan.IdOf).OfType<long>().Select(id => (object?)Ref(id)).ToList();
            keep.Add(Ref(review));
            c.Plan.Put(Vm, label, row, new() { ["tags"] = keep });
            c.Plan.Warnings.Add($"{label}: no longer in Proxmox. Tagged for review; nothing was deleted.");
        }
    }

    private static bool IsManagedRow(JsonNode row) => row["custom_fields"]?[NetBoxClient.InventoryField] is JsonObject inv && (string?)inv["source"] is { Length: > 0 };

    /// <summary>The VM's tags: its own ones kept, the sync's pve-… ones set from Proxmox, plus review when needed. Null leaves tags alone.</summary>
    private static async Task<List<object?>?> TagsForAsync(Ctx c, JsonNode? old, PveGuest g, bool review)
    {
        if (!c.O.Tags && !review && old is not null) return null;
        var result = new List<object?>();
        var have = new HashSet<long>();
        foreach (var t in old?["tags"] as JsonArray ?? [])
        {
            if (t is null || (c.O.Tags && ((string?)t["slug"] ?? "").StartsWith(PveTagPrefix, StringComparison.Ordinal))) continue;
            if (NetBoxPlan.IdOf(t) is { } id && have.Add(id)) result.Add(Ref(id));
        }
        if (old is null) result.Add(Ref(await TagAsync(c, OwnTag, "RemoteMan", "2196f3", "Made by RemoteMan")));
        if (c.O.Tags)
            foreach (var tag in new[] { g.Kind }.Concat(g.Tags).Distinct(StringComparer.Ordinal))
            {
                var slug = Slug(PveTagPrefix + tag);
                if (!slug.StartsWith(PveTagPrefix, StringComparison.Ordinal)) slug = PveTagPrefix + slug;
                result.Add(Ref(await TagAsync(c, slug, $"pve:{tag}", tag is "qemu" or "lxc" ? "e57000" : "9e9e9e", "Proxmox tag, set by RemoteMan")));
            }
        if (review) result.Add(Ref(await ReviewAsync(c)));
        // Same tag twice (a hand-made pve-… tag kept with tags off) would make NetBox refuse the list.
        return result.DistinctBy(r => ((Dictionary<string, object?>)r!)["id"]).ToList();
    }

    private static async Task GuestChildrenAsync(Ctx c, PveGuest g, object vm, JsonNode? oldVm, string label)
    {
        if (g.Disks is { } disks)
        {
            var rows = vm is long id ? await c.Api.RowsAsync(Disk, Q(("virtual_machine_id", id)), c.Ct) : [];
            foreach (var d in disks)
            {
                var old = rows.FirstOrDefault(r => (string?)r["name"] == d.Name);
                c.Plan.Put(Disk, $"{g.VmId}/{d.Name}", old, new() { ["virtual_machine"] = vm, ["name"] = d.Name, ["size"] = d.Size });
            }
        }
        if (g.Interfaces is not { } nics) return;
        var nicRows = vm is long vid ? await c.Api.RowsAsync(VmNic, Q(("virtual_machine_id", vid)), c.Ct) : [];
        object? primary4 = null, primary6 = null;
        foreach (var n in nics)
        {
            var nicLabel = $"{g.VmId}/{n.Name}";
            var old = nicRows.FirstOrDefault(r => (string?)r["name"] == n.Name);
            var nic = c.Plan.Put(VmNic, nicLabel, old, new() { ["virtual_machine"] = vm, ["name"] = n.Name, ["enabled"] = n.Enabled });
            if (!c.O.Addresses) continue;
            if (n.Mac is { } mac) await MacAsync(c, mac, nic, old, "virtualization.vminterface", VmNic, nicLabel);
            foreach (var addr in n.Addresses)
            {
                var ip = await AddressAsync(c, addr, nic, "virtualization.vminterface", nicLabel);
                if (ip is null) continue;
                if (IsV4(addr)) primary4 ??= ip; else primary6 ??= ip;
            }
        }
        await PrimaryAsync(c, Vm, label, vm, oldVm, primary4, primary6);
    }

    /// <summary>Sets primary IPv4/IPv6 when NetBox has none, so the VM or device shows its main address.</summary>
    private static Task PrimaryAsync(Ctx c, string path, string label, object id, JsonNode? old, object? v4, object? v6)
    {
        var f = new Dictionary<string, object?>();
        if (v4 is not null && old?["primary_ip4"] is not JsonObject) f["primary_ip4"] = v4;
        if (v6 is not null && old?["primary_ip6"] is not JsonObject) f["primary_ip6"] = v6;
        if (f.Count > 0) c.Plan.Patch(path, label, id, f);
        return Task.CompletedTask;
    }

    private static bool IsV4(string addr) => IPAddress.TryParse(addr.Split('/')[0], out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

    /// <summary>The address on this interface: made when NetBox doesn't have it, left alone when it's somewhere else.
    /// Returns its id or ref when it is (or will be) on this interface.</summary>
    private static async Task<object?> AddressAsync(Ctx c, string addr, object iface, string model, string label)
    {
        var host = addr.Split('/')[0];
        if (!c.SeenAddresses.Add(host))
        {
            c.Plan.Warnings.Add($"{label}: {host} shows up on more than one interface in Proxmox, written once");
            return null;
        }
        var rows = (await c.Api.RowsAsync(Ip, Q(("address", host)), c.Ct)).Where(r => r["vrf"] is not JsonObject).ToList();
        if (rows.Count == 0)
        {
            if (c.O.Prefixes) await PrefixAsync(c, addr);
            return c.Plan.Put(Ip, $"{label} {addr}", null, new()
            {
                ["address"] = addr, ["status"] = "active", ["assigned_object_type"] = model, ["assigned_object_id"] = iface,
            });
        }
        var r0 = rows[0];
        if (rows.Count == 1 && iface is long ifId && (string?)r0["assigned_object_type"] == model && NetBoxPlan.IdOf(r0["assigned_object_id"]) == ifId)
        {
            if ((string?)r0["address"] != addr) c.Plan.Warnings.Add($"{label}: NetBox has {(string?)r0["address"]} where Proxmox says {addr}; NetBox's kept");
            return r0["id"]!.GetValue<long>();
        }
        c.Plan.Warnings.Add($"{label}: {addr} is already in NetBox somewhere else, left alone");
        return null;
    }

    private static async Task MacAsync(Ctx c, string mac, object iface, JsonNode? oldIface, string model, string ifacePath, string label)
    {
        if (!c.SeenAddresses.Add(mac))
        {
            c.Plan.Warnings.Add($"{label}: MAC {mac} shows up twice in Proxmox, written once");
            return;
        }
        var rows = await c.Api.RowsAsync(Mac, Q(("mac_address", mac)), c.Ct);
        object macId;
        if (rows.Count == 0)
            macId = c.Plan.Put(Mac, $"{label} {mac}", null, new() { ["mac_address"] = mac, ["assigned_object_type"] = model, ["assigned_object_id"] = iface });
        else if (rows.Count == 1 && iface is long ifId && (string?)rows[0]["assigned_object_type"] == model && NetBoxPlan.IdOf(rows[0]["assigned_object_id"]) == ifId)
            macId = rows[0]["id"]!.GetValue<long>();
        else
        {
            c.Plan.Warnings.Add($"{label}: MAC {mac} is already in NetBox somewhere else, left alone");
            return;
        }
        if (oldIface?["primary_mac_address"] is not JsonObject)
            c.Plan.Patch(ifacePath, label, iface, new() { ["primary_mac_address"] = macId });
    }

    private static async Task PrefixAsync(Ctx c, string addr)
    {
        var parts = addr.Split('/');
        if (!IPAddress.TryParse(parts[0], out var ip) || !int.TryParse(parts[1], out var len)) return;
        var max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (len == 0 || len == max) return;
        var net = new IPNetwork(Mask(ip, len), len).ToString();
        if (!c.Prefixes.Add(net)) return;
        var rows = (await c.Api.RowsAsync(Prefix, Q(("prefix", net)), c.Ct)).Where(r => r["vrf"] is not JsonObject).ToList();
        if (rows.Count > 0) return;
        c.Plan.Put(Prefix, net, null, new() { ["prefix"] = net, ["status"] = "active", ["scope_type"] = "dcim.site", ["scope_id"] = c.O.SiteId });
    }

    private static IPAddress Mask(IPAddress ip, int len)
    {
        var b = ip.GetAddressBytes();
        for (var i = 0; i < b.Length; i++)
        {
            var keep = Math.Clamp(len - i * 8, 0, 8);
            b[i] &= (byte)(0xFF << (8 - keep));
        }
        return new IPAddress(b);
    }
}
