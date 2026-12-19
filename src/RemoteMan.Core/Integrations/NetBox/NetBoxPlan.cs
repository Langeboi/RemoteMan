using System.Globalization;
using System.Text.Json.Nodes;

namespace RemoteMan.Core.Integrations.NetBox;

/// <summary>The NetBox reads and writes the Proxmox sync needs; <see cref="NetBoxClient"/> is the real one.</summary>
public interface INetBoxApi
{
    /// <summary>Every object at <paramref name="path"/> (e.g. "dcim/devices") matching the filters.</summary>
    Task<IReadOnlyList<JsonNode>> RowsAsync(string path, IReadOnlyDictionary<string, string>? query = null, CancellationToken ct = default);
    Task<JsonNode> GetAsync(string path, long id, CancellationToken ct = default);
    Task<JsonNode> CreateAsync(string path, JsonNode body, CancellationToken ct = default);
    Task<JsonNode> UpdateAsync(string path, long id, JsonNode body, CancellationToken ct = default);
}

/// <summary>The id of an object an earlier step of the plan creates.</summary>
public sealed record NetBoxRef(int Index);

/// <param name="Id">The object's id (long) to update, a <see cref="NetBoxRef"/> to one made earlier, or null to create.</param>
public sealed record NetBoxStep(string Path, string Label, object? Id, IReadOnlyDictionary<string, object?> Fields)
{
    public bool IsCreate => Id is null;
}

/// <summary>
/// What a sync would change in NetBox: creates and updates only, never a delete. Built by reading NetBox, shown as the
/// dry run, then applied in order. Fields hold plain values, <see cref="NetBoxRef"/>s, lists and dictionaries of them,
/// or JsonNodes.
/// </summary>
public sealed class NetBoxPlan
{
    private readonly List<NetBoxStep> _steps = [];
    public IReadOnlyList<NetBoxStep> Steps => _steps;
    public List<string> Warnings { get; } = [];

    /// <summary>NetBox VM (long or ref) for each Proxmox VM id, for Open in NetBox on console entries.</summary>
    public Dictionary<int, object> Guests { get; } = [];

    public int Creates => _steps.Count(s => s.IsCreate);
    public int Updates => _steps.Count - Creates;

    /// <summary>Creates <paramref name="old"/> null, else updates the fields that differ. Returns the object's id or ref.</summary>
    public object Put(string path, string label, JsonNode? old, Dictionary<string, object?> fields)
    {
        if (old is null)
        {
            _steps.Add(new NetBoxStep(path, label, null, fields));
            return new NetBoxRef(_steps.Count - 1);
        }
        var id = old["id"]!.GetValue<long>();
        var patch = fields.Where(kv => Differs(kv.Key, old[kv.Key], kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        if (patch.Count > 0) _steps.Add(new NetBoxStep(path, label, id, patch));
        return id;
    }

    /// <summary>Updates an object by id or ref without comparing (the caller knows it needs it).</summary>
    public void Patch(string path, string label, object id, Dictionary<string, object?> fields) =>
        _steps.Add(new NetBoxStep(path, label, id, fields));

    /// <summary>One line per change, for the dry run.</summary>
    public IEnumerable<string> Describe() => _steps.Select(s =>
        s.IsCreate ? $"Create {Noun(s.Path)} {s.Label}" : $"Update {Noun(s.Path)} {s.Label}: {string.Join(", ", s.Fields.Keys)}");

    public static string Noun(string path) => path switch
    {
        "virtualization/virtual-machines" => "VM",
        "virtualization/interfaces" => "VM interface",
        "virtualization/virtual-disks" => "virtual disk",
        "virtualization/clusters" => "cluster",
        "virtualization/cluster-types" => "cluster type",
        "dcim/devices" => "device",
        "dcim/interfaces" => "interface",
        "dcim/mac-addresses" => "MAC address",
        "dcim/manufacturers" => "manufacturer",
        "dcim/device-types" => "device type",
        "dcim/device-roles" => "device role",
        "ipam/ip-addresses" => "IP address",
        "ipam/prefixes" => "prefix",
        "extras/tags" => "tag",
        _ => path,
    };

    /// <summary>Makes the changes in order. Stops at the first error, saying how far it got.</summary>
    public async Task<NetBoxApplyResult> ApplyAsync(INetBoxApi api, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var ids = new Dictionary<int, long>();
        for (var i = 0; i < _steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var s = _steps[i];
            progress?.Report($"{i + 1} of {_steps.Count}: {Noun(s.Path)} {s.Label}");
            try
            {
                var body = (JsonObject)ToNode(s.Fields, ids)!;
                if (s.Id is null)
                {
                    var row = await api.CreateAsync(s.Path, body, ct);
                    ids[i] = row["id"]!.GetValue<long>();
                }
                else
                {
                    var id = Resolve(s.Id, ids);
                    await api.UpdateAsync(s.Path, id, body, ct);
                    ids[i] = id;
                }
            }
            catch (NetBoxApiException ex)
            {
                return new NetBoxApplyResult(i, _steps.Count, $"{(s.IsCreate ? "Creating" : "Updating")} {Noun(s.Path)} {s.Label} failed: {ex.Message}", GuestIds(ids));
            }
        }
        return new NetBoxApplyResult(_steps.Count, _steps.Count, null, GuestIds(ids));
    }

    private Dictionary<int, long> GuestIds(Dictionary<int, long> ids)
    {
        var map = new Dictionary<int, long>();
        foreach (var (vmid, id) in Guests)
            if (id is long l) map[vmid] = l;
            else if (id is NetBoxRef r && ids.TryGetValue(r.Index, out var made)) map[vmid] = made;
        return map;
    }

    private static long Resolve(object id, Dictionary<int, long> ids) => id switch
    {
        long l => l,
        NetBoxRef r when ids.TryGetValue(r.Index, out var made) => made,
        _ => throw new NetBoxApiException("The plan refers to an object that wasn't made."),
    };

    /// <summary>A field value as JSON, refs replaced by the ids made so far.</summary>
    public static JsonNode? ToNode(object? v, IReadOnlyDictionary<int, long>? ids = null) => v switch
    {
        null => null,
        JsonNode n => n.DeepClone(),
        NetBoxRef r => ids is not null && ids.TryGetValue(r.Index, out var id) ? JsonValue.Create(id)
            : throw new NetBoxApiException("The plan refers to an object that wasn't made."),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        IReadOnlyDictionary<string, object?> d => new JsonObject(d.Select(kv => KeyValuePair.Create(kv.Key, ToNode(kv.Value, ids)))),
        System.Collections.IEnumerable list => new JsonArray(list.Cast<object?>().Select(x => ToNode(x, ids)).ToArray()),
        _ => JsonValue.Create(Convert.ToString(v, CultureInfo.InvariantCulture)),
    };

    /// <summary>Whether NetBox's current value of a field differs from what the sync wants.</summary>
    public static bool Differs(string key, JsonNode? old, object? target)
    {
        if (target is NetBoxRef) return true;
        if (key == "custom_fields" && target is IReadOnlyDictionary<string, object?> cf)
            return cf.Any(kv => !JsonNode.DeepEquals(old?[kv.Key], ToNode(kv.Value)));
        if (key == "tags" && target is System.Collections.IEnumerable tags and not string)
        {
            var want = new HashSet<long>();
            foreach (var t in tags)
            {
                var id = t is IReadOnlyDictionary<string, object?> d ? d.GetValueOrDefault("id") : t;
                if (id is not long l) return true;
                want.Add(l);
            }
            var have = (old as JsonArray ?? []).Select(IdOf).OfType<long>().ToHashSet();
            return !have.SetEquals(want);
        }
        var o = Scalar(old);
        return target switch
        {
            null => o is not null,
            bool b => o is not bool ob || ob != b,
            int or long or double => !(o switch
            {
                double od => od,
                string os when double.TryParse(os, NumberStyles.Float, CultureInfo.InvariantCulture, out var ps) => ps,
                _ => (double?)null,
            } is { } num && Math.Abs(num - Convert.ToDouble(target, CultureInfo.InvariantCulture)) < 1e-9),
            string s => o is not string os || os != s,
            _ => !JsonNode.DeepEquals(old, ToNode(target)),
        };
    }

    /// <summary>A NetBox value reduced to compare: nested objects to their id or "value" (status, type).</summary>
    private static object? Scalar(JsonNode? n)
    {
        if (n is JsonObject o) n = o["id"] ?? o["value"];
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return (double)l;
        if (v.TryGetValue<string>(out var s)) return s;
        return null;
    }

    public static long? IdOf(JsonNode? n) => n switch
    {
        JsonObject o when o["id"] is JsonValue v && v.TryGetValue<long>(out var id) => id,
        JsonValue v when v.TryGetValue<long>(out var id) => id,
        _ => null,
    };
}

/// <param name="Done">Steps made before an error (all of them when <paramref name="Error"/> is null).</param>
public sealed record NetBoxApplyResult(int Done, int Total, string? Error, IReadOnlyDictionary<int, long> Guests);
