using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteMan.Core.Integrations.NetBox;

/// <summary>
/// Small NetBox REST client. Authenticates with an API token: NetBox 4.5+ tokens (nbt_…) go as Bearer,
/// older 40-character tokens as "Token". Reads, plus creating RemoteMan's two custom fields.
/// </summary>
public sealed class NetBoxClient : INetBoxLookup, INetBoxApi, IDisposable
{
    /// <summary>The newest NetBox major.minor this version was tested against.</summary>
    public static readonly Version Tested = new(4, 7);

    /// <summary>JSON custom field on virtual machines: what Proxmox reports (CPU, memory, disks, backups).</summary>
    public const string InventoryField = "pve_inventory";
    /// <summary>JSON custom field on devices and VMs: how RemoteMan reaches it (local and NAT endpoints).</summary>
    public const string ManagementField = "remoteman_management";

    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string _token;
    private readonly IDisposable? _attached;

    /// <param name="url">NetBox's address, e.g. https://netbox.lab.local (a trailing /api is fine).</param>
    /// <param name="connectVia">Open TCP connections here instead of the URL's host (a jump host's forwarded port, a gateway).</param>
    /// <param name="attached">Disposed with the client, e.g. the SSH tunnel <paramref name="connectVia"/> points at.</param>
    public NetBoxClient(string url, string token, bool ignoreCertificateErrors = true, Func<EndPoint>? connectVia = null,
        HttpMessageHandler? handler = null, IDisposable? attached = null)
    {
        _attached = attached;
        _base = BaseUri(url);
        _token = token.Trim();
        _http = new HttpClient(handler ?? CreateHandler(ignoreCertificateErrors, connectVia)) { Timeout = TimeSpan.FromSeconds(20) };
    }

    public Uri Base => _base;

    /// <summary>NetBox's own address without /api and without a trailing slash: "https://netbox.lab.local".</summary>
    public static Uri BaseUri(string url)
    {
        url = url.Trim();
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https") || u.Host.Length == 0)
            throw new NetBoxApiException($"\"{url}\" isn't a valid NetBox address.");
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        return new UriBuilder(u) { Path = path, Query = "", Fragment = "" }.Uri;
    }

    /// <summary>The Authorization header for a token: Bearer for NetBox 4.5+ tokens (nbt_…), Token for older ones.</summary>
    public static AuthenticationHeaderValue AuthHeader(string token)
    {
        token = token.Trim();
        return token.StartsWith("nbt_", StringComparison.Ordinal)
            ? new AuthenticationHeaderValue("Bearer", token)
            : new AuthenticationHeaderValue("Token", token);
    }

    /// <summary>The NetBox page for an object, for Open in NetBox.</summary>
    public static string WebUrl(string url, NetBoxObjectKind kind, long id)
    {
        var b = BaseUri(url).ToString().TrimEnd('/');
        return kind == NetBoxObjectKind.Device ? $"{b}/dcim/devices/{id}/" : $"{b}/virtualization/virtual-machines/{id}/";
    }

    private static SocketsHttpHandler CreateHandler(bool ignoreCert, Func<EndPoint>? connectVia)
    {
        var h = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseProxy = false,
        };
        if (ignoreCert)
            h.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true };
        if (connectVia is not null)
        {
            h.ConnectCallback = async (ctx, ct) =>
            {
                var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await s.ConnectAsync(connectVia(), ct);
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch { s.Dispose(); throw; }
            };
        }
        return h;
    }

    /// <summary>Checks the address and token, and which of RemoteMan's custom fields are missing.</summary>
    public async Task<NetBoxStatus> TestAsync(CancellationToken ct = default)
    {
        var status = await GetAsync("status/", ct);
        var text = Str(status, "netbox-version");
        if (text.Length == 0) throw new NetBoxApiException("That address answered, but not like NetBox. Check the URL.");
        var version = ParseVersion(text);
        var missing = await MissingFieldsAsync(ct);
        return new NetBoxStatus(version, text, missing);
    }

    /// <summary>"4.7.7", "v4.7.7-docker-3.2.0" → 4.7.7.</summary>
    public static Version ParseVersion(string text)
    {
        var t = text.Trim().TrimStart('v', 'V');
        var end = 0;
        while (end < t.Length && (char.IsDigit(t[end]) || t[end] == '.')) end++;
        return Version.TryParse(t[..end].TrimEnd('.'), out var v) ? v : new Version(0, 0);
    }

    public async Task<IReadOnlyList<string>> MissingFieldsAsync(CancellationToken ct = default)
    {
        var have = (await ListAsync($"extras/custom-fields/?name={InventoryField}&name={ManagementField}", ct))
            .Select(f => Str(f, "name")).ToHashSet(StringComparer.Ordinal);
        return new[] { InventoryField, ManagementField }.Where(n => !have.Contains(n)).ToList();
    }

    /// <summary>Creates the custom fields that are missing. Needs the token's permission to add custom fields.</summary>
    public async Task CreateFieldsAsync(CancellationToken ct = default)
    {
        foreach (var name in await MissingFieldsAsync(ct))
        {
            var body = new JsonObject
            {
                ["name"] = name,
                ["label"] = name == InventoryField ? "Proxmox inventory" : "RemoteMan management",
                ["type"] = "json",
                ["object_types"] = name == InventoryField
                    ? new JsonArray("virtualization.virtualmachine")
                    : new JsonArray("dcim.device", "virtualization.virtualmachine"),
                ["description"] = name == InventoryField
                    ? "Written by RemoteMan from Proxmox. Changes here are overwritten."
                    : "How RemoteMan reaches this: local and NAT endpoints. Written by RemoteMan.",
                ["ui_editable"] = "no",
                ["group_name"] = "RemoteMan",
            };
            await SendAsync(HttpMethod.Post, "extras/custom-fields/", body, ct);
        }
    }

    public async Task<IReadOnlyList<NetBoxChoice>> SitesAsync(CancellationToken ct = default) =>
        (await ListAsync("dcim/sites/?brief=1&ordering=name", ct)).Select(Choice).ToList();

    public async Task<IReadOnlyList<NetBoxChoice>> ClustersAsync(CancellationToken ct = default) =>
        (await ListAsync("virtualization/clusters/?brief=1&ordering=name", ct)).Select(Choice).ToList();

    /// <summary>The device or VM with this id, or null when it's gone.</summary>
    public async Task<NetBoxObject?> GetObjectAsync(NetBoxObjectKind kind, long id, CancellationToken ct = default)
    {
        try
        {
            var o = await GetAsync($"{Path(kind)}{id}/?brief=1", ct);
            return new NetBoxObject(kind, id, Name(o));
        }
        catch (NetBoxApiException ex) when (ex.Status == 404) { return null; }
    }

    /// <summary>Devices and VMs that have this IP address on one of their interfaces (any prefix length).</summary>
    public async Task<IReadOnlyList<NetBoxObject>> ObjectsWithAddressAsync(IPAddress ip, CancellationToken ct = default)
    {
        var found = new List<NetBoxObject>();
        foreach (var a in await ListAsync($"ipam/ip-addresses/?address={Uri.EscapeDataString(ip.ToString())}", ct))
        {
            var owner = a["assigned_object"];
            if (owner?["virtual_machine"] is { } vm && Id(vm) is { } vmId)
                found.Add(new NetBoxObject(NetBoxObjectKind.VirtualMachine, vmId, Name(vm)));
            else if (owner?["device"] is { } dev && Id(dev) is { } devId)
                found.Add(new NetBoxObject(NetBoxObjectKind.Device, devId, Name(dev)));
        }
        return found.Distinct().ToList();
    }

    /// <summary>Devices and VMs with exactly this name, ignoring case.</summary>
    public async Task<IReadOnlyList<NetBoxObject>> ObjectsNamedAsync(string name, CancellationToken ct = default)
    {
        var q = Uri.EscapeDataString(name);
        var found = new List<NetBoxObject>();
        foreach (var kind in new[] { NetBoxObjectKind.VirtualMachine, NetBoxObjectKind.Device })
            foreach (var o in await ListAsync($"{Path(kind)}?brief=1&name__ie={q}", ct))
                if (Id(o) is { } id) found.Add(new NetBoxObject(kind, id, Name(o)));
        return found;
    }

    // ---- INetBoxApi: what the Proxmox sync reads and writes ----

    /// <summary>Every object at <paramref name="path"/> (e.g. "dcim/devices") matching the filters.</summary>
    public async Task<IReadOnlyList<JsonNode>> RowsAsync(string path, IReadOnlyDictionary<string, string>? query = null, CancellationToken ct = default)
    {
        var q = query is null ? "" : string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return await ListAsync($"{path.Trim('/')}/{(q.Length > 0 ? "?" + q : "")}", ct, SyncPages);
    }

    public Task<JsonNode> GetAsync(string path, long id, CancellationToken ct = default) => GetAsync($"{path.Trim('/')}/{id}/", ct);

    public Task<JsonNode> CreateAsync(string path, JsonNode body, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"{path.Trim('/')}/", body, ct);

    public Task<JsonNode> UpdateAsync(string path, long id, JsonNode body, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Patch, $"{path.Trim('/')}/{id}/", body, ct);

    private static string Path(NetBoxObjectKind kind) => kind == NetBoxObjectKind.Device ? "dcim/devices/" : "virtualization/virtual-machines/";

    private static NetBoxChoice Choice(JsonNode n) => new(Id(n) ?? 0, Name(n));

    private static long? Id(JsonNode n) => n["id"] is JsonValue v && v.TryGetValue<long>(out var id) ? id : null;

    private static string Name(JsonNode n) => Str(n, "name") is { Length: > 0 } s ? s : Str(n, "display");

    private static string Str(JsonNode n, string key) => n[key] switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var v => v.ToJsonString().Trim('"'),
    };

    private const int MaxPages = 20;
    /// <summary>The sync reads whole tables (every VM of a cluster, every IP of a range): up to 100,000 rows.</summary>
    private const int SyncPages = 400;

    /// <summary>Every result of a list call, following "next" up to a limit.</summary>
    private async Task<List<JsonNode>> ListAsync(string path, CancellationToken ct, int maxPages = MaxPages)
    {
        var all = new List<JsonNode>();
        var sep = path.Contains('?') ? '&' : '?';
        string? next = $"{path}{sep}limit=250";
        for (var page = 0; next is not null && page < maxPages; page++)
        {
            var doc = await GetAsync(next, ct);
            if (doc["results"] is JsonArray results) all.AddRange(results.Where(r => r is not null)!);
            next = doc["next"] is JsonValue nv && nv.TryGetValue<string>(out var url) && url.Length > 0 ? RelativeApiPath(url) : null;
        }
        return all;
    }

    /// <summary>NetBox's "next" link is absolute; keep only what follows /api/ so it goes to the same place.</summary>
    private static string? RelativeApiPath(string url)
    {
        var i = url.IndexOf("/api/", StringComparison.Ordinal);
        return i < 0 ? null : url[(i + 5)..];
    }

    private Task<JsonNode> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, path, null, ct);

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        // Reads are retried when NetBox is busy or restarting; writes never are, so nothing is made twice.
        for (var attempt = 0; ; attempt++)
        {
            try { return await SendOnceAsync(method, path, body, ct); }
            catch (NetBoxApiException ex) when (method == HttpMethod.Get && attempt < 2 && ex.Status is 429 or 502 or 503 or 504)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct);
            }
        }
    }

    private async Task<JsonNode> SendOnceAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        var uri = new Uri(_base.ToString().TrimEnd('/') + "/api/" + path);
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.Authorization = AuthHeader(_token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (HttpRequestException ex) { throw new NetBoxApiException($"Can't reach NetBox at {_base.Host}: {ex.Message}", ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new NetBoxApiException($"NetBox at {_base.Host} didn't answer in time.", ex); }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            var code = (int)resp.StatusCode;
            if (code is >= 300 and < 400)
                throw new NetBoxApiException($"NetBox redirected to {resp.Headers.Location}. Use that address in the settings.", status: code);
            if (code is 401 or 403)
                throw new NetBoxApiException(code == 401 || text.Contains("Invalid token", StringComparison.OrdinalIgnoreCase)
                    ? "NetBox refused the API token. Check that it's copied whole and hasn't expired."
                    : $"The API token isn't allowed to do this ({Detail(text)}).", status: code);
            if (!resp.IsSuccessStatusCode)
                throw new NetBoxApiException($"NetBox answered HTTP {code} {resp.ReasonPhrase}{(Detail(text) is { Length: > 0 } d ? $": {d}" : "")}.", status: code);
            try { return JsonNode.Parse(text) ?? new JsonObject(); }
            catch (JsonException ex) { throw new NetBoxApiException("NetBox didn't answer with JSON. Check that the URL points at NetBox.", ex, code); }
        }
    }

    /// <summary>NetBox's error text ("detail", or the first field error), cut short.</summary>
    private static string Detail(string text)
    {
        try
        {
            var n = JsonNode.Parse(text);
            var s = n?["detail"]?.ToString() ?? (n as JsonObject)?.FirstOrDefault().Value?.ToJsonString() ?? "";
            return s.Length > 200 ? s[..200] : s;
        }
        catch (JsonException) { return ""; }
    }

    public void Dispose()
    {
        _http.Dispose();
        _attached?.Dispose();
    }
}
