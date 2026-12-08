using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteMan.Core.Discovery;

/// <summary>Names for an address from this PC's own network: reverse DNS and NetBIOS.</summary>
public static class NameLookups
{
    /// <summary>Reverse DNS, and whether the name looks back up to the same address.</summary>
    public static async Task<(string? Name, bool Confirmed)> ReverseDnsAsync(string address, TimeSpan timeout, CancellationToken ct)
    {
        if (!IPAddress.TryParse(address, out var ip)) return (null, false);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip.ToString(), t.Token).WaitAsync(t.Token);
            var name = entry.HostName;
            if (string.IsNullOrEmpty(name) || IPAddress.TryParse(name, out _)) return (null, false);
            try
            {
                var back = await Dns.GetHostAddressesAsync(name, t.Token).WaitAsync(t.Token);
                return (name, back.Any(a => a.Equals(ip)));
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested) { return (name, false); }
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (null, false);
        }
    }

    /// <summary>NetBIOS node status request ("nbtstat -A"): the machine name, and the MAC address it reports.</summary>
    public static async Task<(string? Name, string? Mac)> NetBiosAsync(string address, TimeSpan timeout, CancellationToken ct)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return (null, null);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        try
        {
            var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
            await udp.SendAsync(NodeStatusRequest(id), new IPEndPoint(ip, 137), t.Token);
            while (true)
            {
                var r = await udp.ReceiveAsync(t.Token);
                if (!r.RemoteEndPoint.Address.Equals(ip)) continue;
                return ParseNodeStatus(r.Buffer, id);
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    public static byte[] NodeStatusRequest(ushort id)
    {
        var p = new List<byte> { (byte)(id >> 8), (byte)id, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x20 };
        var name = new byte[16];
        name[0] = (byte)'*';
        foreach (var b in name) { p.Add((byte)('A' + (b >> 4))); p.Add((byte)('A' + (b & 0x0F))); }
        p.AddRange([0x00, 0x00, 0x21, 0x00, 0x01]);
        return p.ToArray();
    }

    public static (string? Name, string? Mac) ParseNodeStatus(byte[] r, ushort id)
    {
        if (r.Length < 57 || (r[0] << 8 | r[1]) != id) return (null, null);
        var at = 12;
        // Question name echoed: length-prefixed labels, or a compression pointer.
        if ((r[at] & 0xC0) == 0xC0) at += 2;
        else { while (at < r.Length && r[at] != 0) at += r[at] + 1; at++; }
        at += 2 + 2 + 4;   // type, class, TTL
        if (at + 3 > r.Length) return (null, null);
        at += 2;           // RDLENGTH
        int count = r[at++];
        string? workstation = null;
        for (var i = 0; i < count && at + 18 <= r.Length; i++, at += 18)
        {
            var nm = Encoding.ASCII.GetString(r, at, 15).TrimEnd(' ', '\0');
            var suffix = r[at + 15];
            var group = (r[at + 16] & 0x80) != 0;
            if (suffix == 0x00 && !group && workstation is null) workstation = nm;
        }
        string? mac = null;
        if (at + 6 <= r.Length)
        {
            var m = r.AsSpan(at, 6).ToArray();
            if (m.Any(b => b != 0)) mac = string.Join(":", m.Select(b => b.ToString("X2")));
        }
        return (workstation is { Length: > 0 } ? workstation : null, mac);
    }
}
