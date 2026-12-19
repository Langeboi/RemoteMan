namespace RemoteMan.Core.Integrations.NetBox;

public sealed class NetBoxApiException(string message, Exception? inner = null, int? status = null) : Exception(message, inner)
{
    /// <summary>The HTTP status NetBox answered with, when it answered at all.</summary>
    public int? Status { get; } = status;
}

/// <summary>The two kinds of NetBox object an entry can point at.</summary>
public enum NetBoxObjectKind
{
    /// <summary>dcim.device: switches, firewalls, servers, Proxmox hosts.</summary>
    Device,
    /// <summary>virtualization.virtualmachine: Proxmox VMs and containers.</summary>
    VirtualMachine,
}

/// <summary>A device or virtual machine in NetBox.</summary>
public sealed record NetBoxObject(NetBoxObjectKind Kind, long Id, string Name)
{
    /// <summary>The form saved on an entry: "dcim.device/12" or "virtualization.virtualmachine/48".</summary>
    public string Ref => $"{ModelName(Kind)}/{Id}";

    public static string ModelName(NetBoxObjectKind kind) => kind == NetBoxObjectKind.Device ? "dcim.device" : "virtualization.virtualmachine";

    /// <summary>Reads <see cref="Ref"/> back. Null when the text isn't one.</summary>
    public static (NetBoxObjectKind Kind, long Id)? ParseRef(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var slash = text.LastIndexOf('/');
        if (slash <= 0 || !long.TryParse(text[(slash + 1)..], out var id) || id <= 0) return null;
        return text[..slash].Trim().ToLowerInvariant() switch
        {
            "dcim.device" => (NetBoxObjectKind.Device, id),
            "virtualization.virtualmachine" => (NetBoxObjectKind.VirtualMachine, id),
            _ => null,
        };
    }
}

/// <summary>A site or cluster for the settings dropdowns.</summary>
public sealed record NetBoxChoice(long Id, string Name);

/// <summary>What Test connection found.</summary>
public sealed record NetBoxStatus(Version Version, string VersionText, IReadOnlyList<string> MissingFields);

/// <summary>A NetBox object found for an entry, and why it was picked.</summary>
public sealed record NetBoxMatch(NetBoxObject Object, string Reason);
