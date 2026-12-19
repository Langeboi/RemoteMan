using System.Net;
using System.Text.Json.Nodes;
using RemoteMan.Core.Integrations.NetBox;
using RemoteMan.Core.Integrations.Proxmox;
using RemoteMan.Core.Model;
using Xunit;

namespace RemoteMan.Tests;

public class NetBoxSyncTests
{
    // ---- fakes ----

    /// <summary>Proxmox API answers by path.</summary>
    private sealed class FakePve(Dictionary<string, string> answers) : IProxmoxApi
    {
        public List<string> Asked { get; } = [];
        public Task<JsonNode?> GetAsync(string path, CancellationToken ct = default)
        {
            Asked.Add(path);
            return answers.TryGetValue(path, out var json)
                ? Task.FromResult(JsonNode.Parse(json))
                : throw new ProxmoxApiException($"no {path}", status: 500);
        }
    }

    /// <summary>An in-memory NetBox that answers like the real one: related objects as {id}, choices as {value}.</summary>
    private sealed class FakeNetBox : INetBoxApi
    {
        private static readonly HashSet<string> Related = ["site", "cluster", "device", "type", "device_type", "role", "manufacturer",
            "virtual_machine", "primary_ip4", "primary_ip6", "primary_mac_address", "vrf"];
        public Dictionary<string, List<JsonObject>> Tables { get; } = [];
        public int Writes { get; private set; }
        private long _next = 100;

        public JsonObject Add(string path, JsonObject row)
        {
            row["id"] ??= ++_next;
            Normalize(row);
            row = Parsed(row);   // stored as JSON text, like a real server's answers
            Table(path).Add(row);
            return row;
        }

        private static JsonObject Parsed(JsonObject row) => JsonNode.Parse(row.ToJsonString())!.AsObject();

        public List<JsonObject> Table(string path) => Tables.TryGetValue(path, out var t) ? t : Tables[path] = [];

        private void Normalize(JsonObject row)
        {
            foreach (var key in row.Select(kv => kv.Key).ToList())
            {
                var v = row[key];
                if (Related.Contains(key) && v is JsonValue jv && jv.TryGetValue<long>(out var id)) row[key] = new JsonObject { ["id"] = id };
                if (key == "status" && v is JsonValue sv && sv.TryGetValue<string>(out var s)) row[key] = new JsonObject { ["value"] = s };
                if (key == "tags" && v is JsonArray tags)
                    row[key] = new JsonArray(tags.Select(t => (JsonNode?)Table(NetBoxSync.Tag).First(x => (long)x["id"]! == NetBoxPlan.IdOf(t)).DeepClone()).ToArray());
            }
        }

        public Task<IReadOnlyList<JsonNode>> RowsAsync(string path, IReadOnlyDictionary<string, string>? query = null, CancellationToken ct = default)
        {
            IEnumerable<JsonObject> rows = Table(path);
            foreach (var (k, v) in query ?? new Dictionary<string, string>())
                rows = rows.Where(r => Matches(r, k, v)).ToList();
            return Task.FromResult<IReadOnlyList<JsonNode>>(rows.Select(r => (JsonNode)r.DeepClone()).ToList());
        }

        private static bool Matches(JsonObject r, string k, string v)
        {
            if (k == "address") return ((string?)r["address"])?.Split('/')[0] == v;
            if (k.EndsWith("_id") && k != "assigned_object_id") return NetBoxPlan.IdOf(r[k[..^3]])?.ToString() == v;
            return string.Equals(r[k]?.ToString(), v, StringComparison.OrdinalIgnoreCase);
        }

        public Task<JsonNode> GetAsync(string path, long id, CancellationToken ct = default) =>
            Table(path).FirstOrDefault(r => (long)r["id"]! == id) is { } row
                ? Task.FromResult<JsonNode>(row.DeepClone())
                : throw new NetBoxApiException("not found", status: 404);

        public Task<JsonNode> CreateAsync(string path, JsonNode body, CancellationToken ct = default)
        {
            Writes++;
            return Task.FromResult<JsonNode>(Add(path, (JsonObject)body.DeepClone()).DeepClone());
        }

        public Task<JsonNode> UpdateAsync(string path, long id, JsonNode body, CancellationToken ct = default)
        {
            Writes++;
            var row = Table(path).First(r => (long)r["id"]! == id);
            foreach (var (k, v) in (JsonObject)body)
            {
                if (k == "custom_fields" && row["custom_fields"] is JsonObject cf)
                    foreach (var (ck, cv) in (JsonObject)v!) cf[ck] = cv?.DeepClone();
                else row[k] = v?.DeepClone();
            }
            Normalize(row);
            var table = Table(path);
            table[table.IndexOf(row)] = row = Parsed(row);
            return Task.FromResult<JsonNode>(row.DeepClone());
        }
    }

    private static FakeNetBox WithSite()
    {
        var nb = new FakeNetBox();
        nb.Add("dcim/sites", new JsonObject { ["id"] = 1, ["name"] = "Lab", ["slug"] = "lab" });
        nb.Add("extras/custom-fields", new JsonObject { ["name"] = NetBoxClient.InventoryField });
        return nb;
    }

    private static readonly NetBoxSyncOptions Options = new() { SiteId = 1 };

    private static Dictionary<string, string> Cluster(bool node2Online = true, string? extraGuest = null) => new()
    {
        ["/cluster/status"] = $$"""
            [{"type":"cluster","name":"lab","quorate":1},
             {"type":"node","name":"pve1","online":1,"local":1},
             {"type":"node","name":"pve2","online":{{(node2Online ? 1 : 0)}}}]
            """,
        ["/nodes/pve1/network"] = """
            [{"iface":"eno1","type":"eth","active":1,"exists":1},
             {"iface":"vmbr0","type":"bridge","cidr":"10.0.0.11/24","gateway":"10.0.0.1","active":1},
             {"iface":"lo","type":"loopback"}]
            """,
        ["/nodes/pve2/network"] = """[{"iface":"vmbr0","type":"bridge","address":"10.0.0.12","netmask":"255.255.255.0","gateway":"10.0.0.1"}]""",
        ["/cluster/resources?type=vm"] = $$"""
            [{"type":"qemu","vmid":101,"node":"pve1","name":"web1","status":"running","maxcpu":2,"maxmem":4294967296,"pool":"prod"},
             {"type":"lxc","vmid":200,"node":"pve2","name":"dns","status":"stopped","maxcpu":1,"maxmem":536870912},
             {"type":"qemu","vmid":9000,"node":"pve1","name":"tmpl","status":"stopped","template":1,"maxcpu":1,"maxmem":1073741824}
             {{extraGuest ?? ""}}]
            """,
        ["/cluster/ha/resources"] = """[{"sid":"vm:101","state":"started","group":"g1"}]""",
        ["/cluster/backup"] = """[{"id":"nightly","enabled":1,"all":1,"storage":"pbs","schedule":"02:00","exclude":"200"}]""",
        ["/nodes/pve1/qemu/101/config?current=1"] = """
            {"name":"web1","net0":"virtio=BC:24:11:00:00:01,bridge=vmbr0,tag=20","ipconfig0":"ip=10.0.20.5/24,gw=10.0.20.1",
             "scsi0":"local-lvm:vm-101-disk-0,size=32G","ide2":"local:iso/debian.iso,media=cdrom","agent":"1","tags":"web;prod",
             "smbios1":"uuid=8c7b1d9e-0000-4000-8000-000000000101","onboot":1}
            """,
        ["/nodes/pve1/qemu/101/agent/network-get-interfaces"] = """
            {"result":[{"name":"eth0","hardware-address":"bc:24:11:00:00:01","ip-addresses":[
              {"ip-address":"10.0.20.5","prefix":24},{"ip-address":"fe80::1","prefix":64},{"ip-address":"2001:db8::5","prefix":64}]},
              {"name":"lo","hardware-address":"00:00:00:00:00:00","ip-addresses":[{"ip-address":"127.0.0.1","prefix":8}]}]}
            """,
        ["/nodes/pve2/lxc/200/config?current=1"] = """
            {"hostname":"dns","net0":"name=eth0,bridge=vmbr0,hwaddr=BC:24:11:00:00:02,ip=10.0.0.53/24,type=veth","rootfs":"local:200/vm-200-disk-0.raw,size=512M"}
            """,
        ["/nodes/pve1/qemu/9000/config?current=1"] = """{"name":"tmpl","template":1}""",
    };

    private static Task<PveSnapshot> ReadAsync(Dictionary<string, string> answers, ProxmoxInventoryOptions? o = null) =>
        ProxmoxInventory.ReadAsync(new FakePve(answers), o ?? new ProxmoxInventoryOptions());

    // ---- Proxmox reading ----

    [Fact]
    public void Disks_sizes_in_megabytes_and_skips_cdroms()
    {
        var cfg = JsonNode.Parse("""{"scsi0":"local:vm-1-disk-0,size=32G","virtio1":"x:y,size=512M","ide2":"local:iso/a.iso,media=cdrom","rootfs":"l:1,size=1T","net0":"virtio=x"}""")!.AsObject();
        var disks = ProxmoxInventory.Disks(cfg).OrderBy(d => d.Name).ToList();
        Assert.Equal(["rootfs", "scsi0", "virtio1"], disks.Select(d => d.Name));
        Assert.Equal([1048576L, 32768L, 512L], disks.Select(d => d.Size));
        Assert.Equal("local:vm-1-disk-0", disks[1].Volume);
    }

    [Theory]
    [InlineData("10.0.0.5/24", "10.0.0.5/24")]
    [InlineData("127.0.0.1/8", null)]
    [InlineData("169.254.1.1/16", null)]
    [InlineData("fe80::1/64", null)]
    [InlineData("2001:DB8::5/64", "2001:db8::5/64")]
    [InlineData("dhcp", null)]
    [InlineData("10.0.0.5/33", null)]
    public void Addresses_are_normalised_and_unusable_ones_dropped(string text, string? expected) =>
        Assert.Equal(expected, ProxmoxInventory.Address(text));

    [Fact]
    public void Host_ports_map_types_and_find_the_gateway()
    {
        var ports = ProxmoxInventory.HostPorts(JsonNode.Parse(Cluster()["/nodes/pve1/network"])!.AsArray());
        Assert.Equal(["eno1", "vmbr0"], ports.Select(p => p.Name));
        Assert.Equal("other", ports[0].Type);
        Assert.Equal("bridge", ports[1].Type);
        Assert.True(ports[1].HasGateway);
        Assert.Equal(["10.0.0.11/24"], ports[1].Addresses);
        var dotted = ProxmoxInventory.HostPorts(JsonNode.Parse(Cluster()["/nodes/pve2/network"])!.AsArray());
        Assert.Equal(["10.0.0.12/24"], dotted[0].Addresses);
    }

    [Fact]
    public async Task Reads_guests_with_interfaces_disks_agent_addresses_and_backups()
    {
        var pve = await ReadAsync(Cluster());
        Assert.Equal("lab", pve.Cluster);
        Assert.Equal("pve:lab", pve.Source);
        Assert.True(pve.Complete);
        Assert.Equal([101, 200], pve.Guests.Select(g => g.VmId));   // the template is left out

        var web = pve.Guests[0];
        Assert.Equal("active", web.Status);
        Assert.Equal(4096, web.Memory);
        Assert.Equal(["prod", "web"], web.Tags);
        var nic = Assert.Single(web.Interfaces!);
        Assert.Equal("BC:24:11:00:00:01", nic.Mac);
        Assert.Equal("20", nic.Vlan);
        Assert.Equal(["10.0.20.5/24", "2001:db8::5/64"], nic.Addresses);   // link-local and the agent's loopback dropped
        Assert.Equal(32768, Assert.Single(web.Disks!).Size);
        Assert.Equal("nightly", web.Info["backups"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("started", web.Info["ha"]!["state"]!.GetValue<string>());
        Assert.Equal("8c7b1d9e-0000-4000-8000-000000000101", web.Uuid);

        var dns = pve.Guests[1];
        Assert.Equal("offline", dns.Status);
        Assert.Empty(dns.Info["backups"]!.AsArray());   // excluded from the job
        Assert.Equal(["10.0.0.53/24"], dns.Interfaces![0].Addresses);
        Assert.Equal(512, dns.Disks![0].Size);
    }

    [Fact]
    public async Task An_offline_node_makes_the_read_incomplete_and_skips_its_guests()
    {
        var pve = await ReadAsync(Cluster(node2Online: false));
        Assert.False(pve.Complete);
        Assert.Equal([101], pve.Guests.Select(g => g.VmId));
        Assert.Contains(pve.Warnings, w => w.StartsWith("200:"));
    }

    [Fact]
    public async Task Extras_can_be_left_out()
    {
        var pve = await ReadAsync(Cluster(), new ProxmoxInventoryOptions { Interfaces = false, Disks = false, HostInterfaces = false, IncludeTemplates = true });
        Assert.Equal([101, 200, 9000], pve.Guests.Select(g => g.VmId));
        Assert.All(pve.Guests, g => { Assert.Null(g.Interfaces); Assert.Null(g.Disks); });
        Assert.All(pve.Nodes, n => Assert.Empty(n.Ports));
    }

    // ---- planning and writing ----

    [Fact]
    public async Task First_sync_creates_everything_and_a_second_changes_nothing()
    {
        var nb = WithSite();
        var pve = await ReadAsync(Cluster());
        var plan = await NetBoxSync.PlanAsync(nb, pve, Options);
        Assert.Equal(0, plan.Updates - plan.Steps.Count(s => s.Id is NetBoxRef));   // only creates and patches of new objects
        var result = await plan.ApplyAsync(nb);
        Assert.Null(result.Error);

        var cluster = Assert.Single(nb.Table(NetBoxSync.Cluster));
        Assert.Equal("lab", (string?)cluster["name"]);
        Assert.Equal(["pve1", "pve2"], nb.Table(NetBoxSync.Device).Select(d => (string?)d["name"]));
        var vms = nb.Table(NetBoxSync.Vm);
        Assert.Equal(["web1", "dns"], vms.Select(v => (string?)v["name"]));
        var web = vms[0];
        Assert.Equal(101, web["custom_fields"]![NetBoxClient.InventoryField]!["vmid"]!.GetValue<int>());
        Assert.Equal("active", web["status"]!["value"]!.GetValue<string>());
        Assert.Equal(NetBoxPlan.IdOf(nb.Table(NetBoxSync.Device)[0]), NetBoxPlan.IdOf(web["device"]));
        Assert.Contains(web["tags"]!.AsArray(), t => (string?)t!["slug"] == "pve-web");
        Assert.Contains(web["tags"]!.AsArray(), t => (string?)t!["slug"] == NetBoxSync.OwnTag);

        var ip = nb.Table(NetBoxSync.Ip).Single(i => (string?)i["address"] == "10.0.20.5/24");
        Assert.Equal(NetBoxPlan.IdOf(ip), NetBoxPlan.IdOf(web["primary_ip4"]));
        Assert.NotNull(web["primary_ip6"]);
        var host = nb.Table(NetBoxSync.Device)[0];
        Assert.Equal("10.0.0.11/24", nb.Table(NetBoxSync.Ip).Single(i => NetBoxPlan.IdOf(i) == NetBoxPlan.IdOf(host["primary_ip4"]))["address"]!.GetValue<string>());
        Assert.Equal(2, nb.Table(NetBoxSync.Mac).Count);   // one per guest (the host port reports none here)
        Assert.Equal([101, 200], result.Guests.Keys.Order());

        var again = await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options);
        Assert.Empty(again.Describe());
    }

    [Fact]
    public async Task A_change_in_Proxmox_becomes_an_update_of_just_that_field()
    {
        var nb = WithSite();
        await (await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options)).ApplyAsync(nb);
        var answers = Cluster();
        answers["/cluster/resources?type=vm"] = answers["/cluster/resources?type=vm"].Replace("\"maxcpu\":2", "\"maxcpu\":4");
        var plan = await NetBoxSync.PlanAsync(nb, await ReadAsync(answers), Options);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(NetBoxSync.Vm, step.Path);
        Assert.Equal(["vcpus"], step.Fields.Keys);
    }

    [Fact]
    public async Task A_hand_made_VM_with_the_same_name_is_adopted_and_tagged_for_review()
    {
        var nb = WithSite();
        var cl = nb.Add(NetBoxSync.Cluster, new JsonObject { ["name"] = "lab" });
        var mine = nb.Add(NetBoxSync.Vm, new JsonObject { ["name"] = "web1", ["cluster"] = (long)cl["id"]!, ["custom_fields"] = new JsonObject(), ["tags"] = new JsonArray() });
        var plan = await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options);
        await plan.ApplyAsync(nb);
        var web = nb.Table(NetBoxSync.Vm).Single(v => (string?)v["name"] == "web1");
        Assert.Equal((long)mine["id"]!, (long)web["id"]!);
        Assert.Contains(web["tags"]!.AsArray(), t => (string?)t!["slug"] == NetBoxSync.ReviewTag);
        Assert.Contains(plan.Warnings, w => w.Contains("matched by name"));
    }

    [Fact]
    public async Task A_VM_gone_from_Proxmox_is_tagged_not_deleted_and_only_after_a_complete_read()
    {
        var nb = WithSite();
        var extra = """,{"type":"qemu","vmid":102,"node":"pve1","name":"old","status":"stopped","maxcpu":1,"maxmem":1073741824}""";
        var withOld = Cluster(extraGuest: extra);
        withOld["/nodes/pve1/qemu/102/config?current=1"] = "{}";
        await (await NetBoxSync.PlanAsync(nb, await ReadAsync(withOld), Options)).ApplyAsync(nb);
        Assert.Equal(3, nb.Table(NetBoxSync.Vm).Count);

        var partial = await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster(node2Online: false)), Options);
        Assert.DoesNotContain(partial.Steps, s => s.Label.StartsWith("102"));

        var plan = await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options);
        await plan.ApplyAsync(nb);
        var old = nb.Table(NetBoxSync.Vm).Single(v => (string?)v["name"] == "old");
        Assert.Contains(old["tags"]!.AsArray(), t => (string?)t!["slug"] == NetBoxSync.ReviewTag);
        Assert.Equal(3, nb.Table(NetBoxSync.Vm).Count);
        Assert.Contains(plan.Warnings, w => w.Contains("no longer in Proxmox"));
    }

    [Fact]
    public async Task An_address_already_used_elsewhere_is_left_alone()
    {
        var nb = WithSite();
        nb.Add(NetBoxSync.Ip, new JsonObject { ["address"] = "10.0.0.53/24", ["assigned_object_type"] = "dcim.interface", ["assigned_object_id"] = 999 });
        var plan = await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options);
        Assert.DoesNotContain(plan.Steps, s => s.Path == NetBoxSync.Ip && s.Label.Contains("10.0.0.53"));
        Assert.Contains(plan.Warnings, w => w.Contains("10.0.0.53/24 is already in NetBox somewhere else"));
    }

    [Fact]
    public async Task Two_guests_with_one_name_get_their_id_added()
    {
        var nb = WithSite();
        var answers = Cluster();
        answers["/cluster/resources?type=vm"] = answers["/cluster/resources?type=vm"].Replace("\"name\":\"dns\"", "\"name\":\"web1\"");
        var plan = await NetBoxSync.PlanAsync(nb, await ReadAsync(answers), Options);
        await plan.ApplyAsync(nb);
        Assert.Equal(["web1", "web1 (200)"], nb.Table(NetBoxSync.Vm).Select(v => (string?)v["name"]));
    }

    [Fact]
    public async Task Extras_off_write_no_addresses_tags_or_disks()
    {
        var nb = WithSite();
        var pve = await ReadAsync(Cluster(), new ProxmoxInventoryOptions { Disks = false });
        await (await NetBoxSync.PlanAsync(nb, pve, Options with { Addresses = false, Tags = false })).ApplyAsync(nb);
        Assert.Empty(nb.Table(NetBoxSync.Ip));
        Assert.Empty(nb.Table(NetBoxSync.Mac));
        Assert.Empty(nb.Table(NetBoxSync.Disk));
        Assert.DoesNotContain(nb.Table(NetBoxSync.Tag), t => ((string?)t["slug"])!.StartsWith("pve-"));
    }

    [Fact]
    public async Task Prefixes_are_made_once_per_network_when_asked()
    {
        var nb = WithSite();
        await (await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options with { Prefixes = true })).ApplyAsync(nb);
        var prefixes = nb.Table(NetBoxSync.Prefix).Select(p => (string?)p["prefix"]).Order().ToList();
        Assert.Equal(["10.0.0.0/24", "10.0.20.0/24", "2001:db8::/64"], prefixes);
    }

    [Fact]
    public async Task A_missing_custom_field_is_a_clear_error()
    {
        var nb = new FakeNetBox();
        nb.Add("dcim/sites", new JsonObject { ["id"] = 1, ["name"] = "Lab" });
        var ex = await Assert.ThrowsAsync<NetBoxApiException>(async () => await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options));
        Assert.Contains("Create fields", ex.Message);
    }

    [Fact]
    public async Task No_site_is_a_clear_error()
    {
        var ex = await Assert.ThrowsAsync<NetBoxApiException>(() => NetBoxSync.PlanAsync(new FakeNetBox(), new PveSnapshot("lab", "pve:lab", [], [], true, []), new NetBoxSyncOptions()));
        Assert.Contains("Pick a site", ex.Message);
    }

    [Fact]
    public async Task Apply_stops_at_an_error_and_says_how_far_it_got()
    {
        var nb = new FailingNetBox(failOn: 3);
        nb.Add("dcim/sites", new JsonObject { ["id"] = 1, ["name"] = "Lab" });
        nb.Add("extras/custom-fields", new JsonObject { ["name"] = NetBoxClient.InventoryField });
        var plan = await NetBoxSync.PlanAsync(nb, await ReadAsync(Cluster()), Options);
        var result = await plan.ApplyAsync(nb);
        Assert.Equal(2, result.Done);
        Assert.Contains("failed", result.Error);
    }

    private sealed class FailingNetBox(int failOn) : INetBoxApi
    {
        private readonly FakeNetBox _inner = new();
        private int _writes;
        public void Add(string path, JsonObject row) => _inner.Add(path, row);
        public Task<IReadOnlyList<JsonNode>> RowsAsync(string path, IReadOnlyDictionary<string, string>? query = null, CancellationToken ct = default) => _inner.RowsAsync(path, query, ct);
        public Task<JsonNode> GetAsync(string path, long id, CancellationToken ct = default) => _inner.GetAsync(path, id, ct);
        public Task<JsonNode> CreateAsync(string path, JsonNode body, CancellationToken ct = default) =>
            ++_writes == failOn ? throw new NetBoxApiException("HTTP 400", status: 400) : _inner.CreateAsync(path, body, ct);
        public Task<JsonNode> UpdateAsync(string path, long id, JsonNode body, CancellationToken ct = default) =>
            ++_writes == failOn ? throw new NetBoxApiException("HTTP 400", status: 400) : _inner.UpdateAsync(path, id, body, ct);
    }

    [Theory]
    [InlineData("status", """{"value":"active","label":"Active"}""", "active", false)]
    [InlineData("status", """{"value":"offline","label":"Offline"}""", "active", true)]
    [InlineData("cluster", """{"id":5,"name":"lab"}""", 5L, false)]
    [InlineData("vcpus", "2.0", 2.0, false)]
    [InlineData("vcpus", "\"2.00\"", 2.0, false)]
    [InlineData("memory", "4096", 4096L, false)]
    [InlineData("name", "\"101\"", "101", false)]
    [InlineData("enabled", "true", false, true)]
    public void Differs_compares_like_NetBox_answers(string key, string old, object target, bool differs) =>
        Assert.Equal(differs, NetBoxPlan.Differs(key, JsonNode.Parse(old), target));

    // ---- Open in NetBox for Proxmox console entries ----

    private sealed class Lookup : INetBoxLookup
    {
        public Task<NetBoxObject?> GetObjectAsync(NetBoxObjectKind kind, long id, CancellationToken ct = default) =>
            Task.FromResult<NetBoxObject?>(new NetBoxObject(kind, id, $"#{id}"));
        public Task<IReadOnlyList<NetBoxObject>> ObjectsWithAddressAsync(IPAddress ip, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<NetBoxObject>>([new NetBoxObject(NetBoxObjectKind.Device, 1, "pve1")]);
        public Task<IReadOnlyList<NetBoxObject>> ObjectsNamedAsync(string name, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<NetBoxObject>>([new NetBoxObject(NetBoxObjectKind.VirtualMachine, 7, name)]);
    }

    [Fact]
    public async Task A_Proxmox_console_entry_opens_its_VM_not_the_host()
    {
        var e = new Entry { Kind = EntryKind.Proxmox, Name = "web1", Proxmox = new ProxmoxSettings { VmId = 101 } };
        e.Endpoints.Add(new HostEndpoint("10.0.0.11", 8006));
        var viaMap = await NetBoxLocator.FindAsync(e, new Lookup(), default, new Dictionary<int, long> { [101] = 48 });
        Assert.Equal(48, viaMap!.Object.Id);
        Assert.Equal("Proxmox VM 101", viaMap.Reason);
        var byName = await NetBoxLocator.FindAsync(e, new Lookup());
        Assert.Equal(NetBoxObjectKind.VirtualMachine, byName!.Object.Kind);
    }
}
