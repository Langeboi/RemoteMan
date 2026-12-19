using System.Net;
using RemoteMan.Core.Model;

namespace RemoteMan.Core.Integrations.NetBox;

/// <summary>The NetBox reads <see cref="NetBoxLocator"/> needs; <see cref="NetBoxClient"/> is the real one.</summary>
public interface INetBoxLookup
{
    Task<NetBoxObject?> GetObjectAsync(NetBoxObjectKind kind, long id, CancellationToken ct = default);
    Task<IReadOnlyList<NetBoxObject>> ObjectsWithAddressAsync(IPAddress ip, CancellationToken ct = default);
    Task<IReadOnlyList<NetBoxObject>> ObjectsNamedAsync(string name, CancellationToken ct = default);
}

/// <summary>
/// Finds the NetBox device or VM for an entry, for Open in NetBox: the saved link first, then each of the entry's
/// IP addresses in order (main first), then its name. An address or name that two objects share is skipped,
/// so a shared NAT address never opens the wrong machine.
/// </summary>
public static class NetBoxLocator
{
    /// <param name="proxmoxGuests">NetBox VM ids by Proxmox VM id, from the last Proxmox sync.</param>
    public static async Task<NetBoxMatch?> FindAsync(Entry e, INetBoxLookup netbox, CancellationToken ct = default,
        IReadOnlyDictionary<int, long>? proxmoxGuests = null)
    {
        if (NetBoxObject.ParseRef(e.NetBoxObject) is { } saved
            && await netbox.GetObjectAsync(saved.Kind, saved.Id, ct) is { } linked)
            return new NetBoxMatch(linked, "Saved link");

        // A Proxmox console entry points at the Proxmox host, so its address would find the host, not the VM.
        var console = e.Kind == EntryKind.Proxmox;
        if (console && e.Proxmox is { } px && proxmoxGuests?.TryGetValue(px.VmId, out var vmId) == true
            && await netbox.GetObjectAsync(NetBoxObjectKind.VirtualMachine, vmId, ct) is { } guest)
            return new NetBoxMatch(guest, $"Proxmox VM {px.VmId}");

        foreach (var ip in console ? [] : Addresses(e))
        {
            var owners = await netbox.ObjectsWithAddressAsync(ip, ct);
            if (owners.Count == 1) return new NetBoxMatch(owners[0], $"Has the address {ip}");
        }

        foreach (var name in console ? Names(e).Take(1) : Names(e))
        {
            var named = await netbox.ObjectsNamedAsync(name, ct);
            if (console) named = named.Where(o => o.Kind == NetBoxObjectKind.VirtualMachine).ToList();
            if (named.Count == 1) return new NetBoxMatch(named[0], $"Named {named[0].Name}");
        }
        return null;
    }

    /// <summary>The entry's IP addresses in the order RemoteMan tries them; host names are left out.</summary>
    public static IEnumerable<IPAddress> Addresses(Entry e)
    {
        var seen = new HashSet<IPAddress>();
        foreach (var host in Hosts(e))
            if (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && seen.Add(ip))
                yield return ip;
    }

    /// <summary>The entry's name without a bracket suffix, then the first label of each host name.</summary>
    public static IEnumerable<string> Names(Entry e)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var name = e.Name.Trim();
        var bracket = name.IndexOfAny(['(', '[']);
        if (bracket > 0) name = name[..bracket].Trim();
        if (name.Length > 0 && seen.Add(name)) yield return name;
        foreach (var host in Hosts(e))
        {
            if (IPAddress.TryParse(host.Trim('[', ']'), out _)) continue;
            var label = host.Split('.')[0].Trim();
            if (label.Length > 0 && seen.Add(label)) yield return label;
        }
    }

    private static IEnumerable<string> Hosts(Entry e)
    {
        foreach (var p in e.Endpoints)
            if (!string.IsNullOrWhiteSpace(p.Host)) yield return p.Host.Trim();
        if (e.Web?.Url is { Length: > 0 } url && Uri.TryCreate(url.Contains("://") ? url : "https://" + url, UriKind.Absolute, out var u) && u.Host.Length > 0)
            yield return u.Host;
    }
}
