using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using RemoteMan.Core.Integrations.NetBox;
using RemoteMan.Core.Model;
using Xunit;

namespace RemoteMan.Tests;

public class NetBoxTests
{
    /// <summary>Answers NetBox API paths from a table and records every request.</summary>
    private sealed class FakeNetBox(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string? Auth, string? Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Headers.Authorization?.ToString(), body));
            var (code, text) = answer(request, body);
            return new HttpResponseMessage(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static string Page(params JsonNode[] results) => new JsonObject
    {
        ["count"] = results.Length, ["next"] = null, ["previous"] = null, ["results"] = new JsonArray(results),
    }.ToJsonString();

    private static Entry Ssh(string name, params string[] hosts)
    {
        var e = new Entry { Kind = EntryKind.Ssh, Name = name, Ssh = new SshSettings() };
        foreach (var h in hosts) e.Endpoints.Add(new HostEndpoint(h, 22));
        return e;
    }

    [Theory]
    [InlineData("netbox.lab.local", "https://netbox.lab.local/")]
    [InlineData("https://netbox.lab.local/", "https://netbox.lab.local/")]
    [InlineData("https://netbox.lab.local/api/", "https://netbox.lab.local/")]
    [InlineData("http://10.0.0.5:8000/netbox/api", "http://10.0.0.5:8000/netbox")]
    public void Base_address_drops_api_and_trailing_slash(string typed, string expected) =>
        Assert.Equal(expected, NetBoxClient.BaseUri(typed).ToString());

    [Fact]
    public void Bad_address_is_refused_in_words()
    {
        var ex = Assert.Throws<NetBoxApiException>(() => NetBoxClient.BaseUri("ftp://x"));
        Assert.Contains("isn't a valid NetBox address", ex.Message);
    }

    [Fact]
    public void New_tokens_use_bearer_and_old_ones_token()
    {
        Assert.Equal("Bearer nbt_abc.def", NetBoxClient.AuthHeader(" nbt_abc.def ").ToString());
        Assert.Equal("Token 0123456789abcdef0123456789abcdef01234567", NetBoxClient.AuthHeader("0123456789abcdef0123456789abcdef01234567").ToString());
    }

    [Fact]
    public void Web_urls_point_at_the_object_pages()
    {
        Assert.Equal("https://nb.lab/dcim/devices/12/", NetBoxClient.WebUrl("nb.lab/api", NetBoxObjectKind.Device, 12));
        Assert.Equal("https://nb.lab/sub/virtualization/virtual-machines/48/", NetBoxClient.WebUrl("https://nb.lab/sub/", NetBoxObjectKind.VirtualMachine, 48));
    }

    [Theory]
    [InlineData("4.7.7", 4, 7)]
    [InlineData("v4.7.7-Docker-3.4.1", 4, 7)]
    [InlineData("4.5", 4, 5)]
    public void Versions_are_read_from_status(string text, int major, int minor)
    {
        var v = NetBoxClient.ParseVersion(text);
        Assert.Equal((major, minor), (v.Major, v.Minor));
    }

    [Fact]
    public void Saved_links_round_trip()
    {
        var o = new NetBoxObject(NetBoxObjectKind.VirtualMachine, 48, "web-01");
        Assert.Equal("virtualization.virtualmachine/48", o.Ref);
        Assert.Equal((NetBoxObjectKind.VirtualMachine, 48L), NetBoxObject.ParseRef(o.Ref));
        Assert.Equal((NetBoxObjectKind.Device, 12L), NetBoxObject.ParseRef("dcim.device/12"));
        Assert.Null(NetBoxObject.ParseRef("dcim.site/3"));
        Assert.Null(NetBoxObject.ParseRef("dcim.device/x"));
        Assert.Null(NetBoxObject.ParseRef(null));
    }

    [Fact]
    public void Saved_link_is_kept_in_the_entry_payload()
    {
        var e = Ssh("web-01", "192.0.2.4");
        e.NetBoxObject = "virtualization.virtualmachine/48";
        var back = new Entry { Kind = EntryKind.Ssh };
        RemoteMan.Core.Storage.EntryJson.ApplyPayload(back, RemoteMan.Core.Storage.EntryJson.ToPayload(e));
        Assert.Equal("virtualization.virtualmachine/48", back.NetBoxObject);
    }

    [Fact]
    public async Task Test_reads_the_version_and_the_missing_fields()
    {
        var fake = new FakeNetBox((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/status/" => (HttpStatusCode.OK, """{"netbox-version":"4.7.7","django-version":"5.2"}"""),
            "/api/extras/custom-fields/" => (HttpStatusCode.OK, Page(new JsonObject { ["id"] = 1, ["name"] = "pve_inventory" })),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        using var c = new NetBoxClient("https://nb.lab", "nbt_k.s", handler: fake);
        var status = await c.TestAsync();
        Assert.Equal(new Version(4, 7, 7), status.Version);
        Assert.Equal(["remoteman_management"], status.MissingFields);
        Assert.All(fake.Requests, r => Assert.Equal("Bearer nbt_k.s", r.Auth));
    }

    [Fact]
    public async Task Something_that_isnt_netbox_is_reported()
    {
        var fake = new FakeNetBox((_, _) => (HttpStatusCode.OK, """{"hello":"world"}"""));
        using var c = new NetBoxClient("https://nb.lab", "t", handler: fake);
        var ex = await Assert.ThrowsAsync<NetBoxApiException>(() => c.TestAsync());
        Assert.Contains("not like NetBox", ex.Message);
    }

    [Fact]
    public async Task A_refused_token_says_so()
    {
        var fake = new FakeNetBox((_, _) => (HttpStatusCode.Forbidden, """{"detail":"Invalid token"}"""));
        using var c = new NetBoxClient("https://nb.lab", "t", handler: fake);
        var ex = await Assert.ThrowsAsync<NetBoxApiException>(() => c.TestAsync());
        Assert.Contains("refused the API token", ex.Message);
    }

    [Fact]
    public async Task Creating_fields_adds_only_the_missing_one_as_json()
    {
        var fake = new FakeNetBox((req, _) => req.Method == HttpMethod.Get
            ? (HttpStatusCode.OK, Page(new JsonObject { ["id"] = 1, ["name"] = "pve_inventory" }))
            : (HttpStatusCode.Created, """{"id":2}"""));
        using var c = new NetBoxClient("https://nb.lab", "t", handler: fake);
        await c.CreateFieldsAsync();
        var post = Assert.Single(fake.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("/api/extras/custom-fields/", post.PathAndQuery);
        var body = JsonNode.Parse(post.Body!)!;
        Assert.Equal("remoteman_management", (string)body["name"]!);
        Assert.Equal("json", (string)body["type"]!);
        Assert.Equal(["dcim.device", "virtualization.virtualmachine"], body["object_types"]!.AsArray().Select(x => (string)x!));
    }

    [Fact]
    public async Task Lists_follow_the_next_link()
    {
        var fake = new FakeNetBox((req, _) => req.RequestUri!.Query.Contains("offset=250")
            ? (HttpStatusCode.OK, Page(new JsonObject { ["id"] = 2, ["name"] = "Aarhus" }))
            : (HttpStatusCode.OK, new JsonObject
            {
                ["count"] = 2, ["next"] = "https://nb.lab/api/dcim/sites/?brief=1&limit=250&offset=250&ordering=name",
                ["results"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "Copenhagen" }),
            }.ToJsonString()));
        using var c = new NetBoxClient("https://nb.lab", "t", handler: fake);
        var sites = await c.SitesAsync();
        Assert.Equal(["Copenhagen", "Aarhus"], sites.Select(s => s.Name));
    }

    [Fact]
    public async Task Address_owners_are_read_from_interfaces()
    {
        var fake = new FakeNetBox((_, _) => (HttpStatusCode.OK, Page(
            new JsonObject { ["id"] = 7, ["address"] = "192.0.2.4/24", ["assigned_object_type"] = "virtualization.vminterface",
                ["assigned_object"] = new JsonObject { ["id"] = 3, ["name"] = "net0", ["virtual_machine"] = new JsonObject { ["id"] = 48, ["name"] = "web-01" } } },
            new JsonObject { ["id"] = 8, ["address"] = "192.0.2.4/32", ["assigned_object"] = null })));
        using var c = new NetBoxClient("https://nb.lab", "t", handler: fake);
        var found = await c.ObjectsWithAddressAsync(IPAddress.Parse("192.0.2.4"));
        Assert.Equal([new NetBoxObject(NetBoxObjectKind.VirtualMachine, 48, "web-01")], found);
        Assert.Contains("address=192.0.2.4", fake.Requests[0].PathAndQuery);
    }

    private sealed class FakeLookup : INetBoxLookup
    {
        public Dictionary<(NetBoxObjectKind, long), NetBoxObject> Objects { get; } = new();
        public Dictionary<string, List<NetBoxObject>> ByAddress { get; } = new();
        public Dictionary<string, List<NetBoxObject>> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Asked { get; } = new();

        public Task<NetBoxObject?> GetObjectAsync(NetBoxObjectKind kind, long id, CancellationToken ct = default)
        { Asked.Add($"get {id}"); return Task.FromResult(Objects.GetValueOrDefault((kind, id))); }
        public Task<IReadOnlyList<NetBoxObject>> ObjectsWithAddressAsync(IPAddress ip, CancellationToken ct = default)
        { Asked.Add($"ip {ip}"); return Task.FromResult<IReadOnlyList<NetBoxObject>>(ByAddress.GetValueOrDefault(ip.ToString()) ?? []); }
        public Task<IReadOnlyList<NetBoxObject>> ObjectsNamedAsync(string name, CancellationToken ct = default)
        { Asked.Add($"name {name}"); return Task.FromResult<IReadOnlyList<NetBoxObject>>(ByName.GetValueOrDefault(name) ?? []); }
    }

    private static readonly NetBoxObject Web = new(NetBoxObjectKind.VirtualMachine, 48, "web-01");
    private static readonly NetBoxObject Build = new(NetBoxObjectKind.VirtualMachine, 49, "build-01");
    private static readonly NetBoxObject Edge = new(NetBoxObjectKind.Device, 12, "fg-edge");

    [Fact]
    public async Task Saved_link_wins()
    {
        var nb = new FakeLookup();
        nb.Objects[(NetBoxObjectKind.Device, 12)] = Edge;
        nb.ByAddress["192.0.2.4"] = [Web];
        var e = Ssh("web-01", "192.0.2.4");
        e.NetBoxObject = Edge.Ref;
        var m = await NetBoxLocator.FindAsync(e, nb);
        Assert.Equal(Edge, m!.Object);
        Assert.Equal("Saved link", m.Reason);
    }

    [Fact]
    public async Task A_gone_saved_link_falls_back_to_the_address()
    {
        var nb = new FakeLookup();
        nb.ByAddress["192.0.2.4"] = [Web];
        var e = Ssh("web-01", "192.0.2.4");
        e.NetBoxObject = "dcim.device/99";
        Assert.Equal(Web, (await NetBoxLocator.FindAsync(e, nb))!.Object);
    }

    [Fact]
    public async Task Shared_nat_address_is_skipped_for_the_local_one()
    {
        // 203.0.113.5 is the shared public IP (two machines have it recorded); the fallback is the local IP.
        var nb = new FakeLookup();
        nb.ByAddress["203.0.113.5"] = [Web, Build];
        nb.ByAddress["192.0.2.4"] = [Web];
        var m = await NetBoxLocator.FindAsync(Ssh("web-01 via NAT", "203.0.113.5", "192.0.2.4"), nb);
        Assert.Equal(Web, m!.Object);
        Assert.Equal("Has the address 192.0.2.4", m.Reason);
    }

    [Fact]
    public async Task Falls_back_to_the_name_without_a_bracket_suffix()
    {
        var nb = new FakeLookup();
        nb.ByAddress["203.0.113.5"] = [Web, Build];
        nb.ByName["fg-edge"] = [Edge];
        var m = await NetBoxLocator.FindAsync(Ssh("fg-edge (Firewall)", "203.0.113.5"), nb);
        Assert.Equal(Edge, m!.Object);
        Assert.Contains("ip 203.0.113.5", nb.Asked);
        Assert.Contains("name fg-edge", nb.Asked);
    }

    [Fact]
    public async Task Host_name_label_is_tried_when_the_entry_name_differs()
    {
        var nb = new FakeLookup();
        nb.ByName["web-01"] = [Web];
        Assert.Equal(Web, (await NetBoxLocator.FindAsync(Ssh("Company website", "web-01.lab.local"), nb))!.Object);
    }

    [Fact]
    public async Task Nothing_found_is_null()
    {
        Assert.Null(await NetBoxLocator.FindAsync(Ssh("new box", "192.0.2.99"), new FakeLookup()));
    }

    [Fact]
    public void Web_entries_use_the_host_of_their_url()
    {
        var e = new Entry { Kind = EntryKind.Web, Name = "Proxmox", Web = new WebSettings { Url = "https://192.0.2.1:8006/" } };
        Assert.Equal([IPAddress.Parse("192.0.2.1")], NetBoxLocator.Addresses(e));
    }
}
