using System.Net;
using System.Net.Sockets;

namespace RemoteMan.Core.Discovery;

/// <summary>
/// The addresses a scan covers, from what people type: "10.0.10.0/24", "10.0.10.20-60", "10.0.10.20-10.0.11.5",
/// "192.168.1.7" or a host name, several separated by commas, spaces or new lines.
/// For a subnet the network and broadcast addresses are left out (except /31 and /32).
/// </summary>
public static class ScanRange
{
    /// <summary>More than this many addresses in one scan is refused: a /20 (4096) is the largest sensible lab subnet.</summary>
    public const int MaxHosts = 4096;

    public sealed record Parsed(IReadOnlyList<string> Hosts, IReadOnlyList<string> Errors)
    {
        public bool Ok => Errors.Count == 0 && Hosts.Count > 0;
    }

    public static Parsed Parse(string? text) => Parse([text ?? ""]);

    public static Parsed Parse(IEnumerable<string> ranges)
    {
        var hosts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        foreach (var part in ranges.SelectMany(Split))
        {
            if (!TryExpand(part, out var list, out var error)) { errors.Add(error!); continue; }
            foreach (var h in list)
            {
                if (seen.Add(h)) hosts.Add(h);
                if (hosts.Count > MaxHosts)
                {
                    errors.Add($"That's more than {MaxHosts} addresses. Scan a /20 or smaller at a time.");
                    return new Parsed(hosts.Take(MaxHosts).ToList(), errors);
                }
            }
        }
        return new Parsed(hosts, errors);
    }

    /// <summary>How many addresses a single range holds (0 when it doesn't parse), for showing next to it.</summary>
    public static int Count(string? text)
    {
        var p = Parse(text);
        return p.Errors.Count == 0 ? p.Hosts.Count : 0;
    }

    private static IEnumerable<string> Split(string text) =>
        text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static bool TryExpand(string part, out List<string> hosts, out string? error)
    {
        hosts = new();
        error = null;
        part = part.Trim();
        if (part.Length == 0) { error = "Empty range."; return false; }

        // 10.0.0.0/24
        var slash = part.IndexOf('/');
        if (slash > 0)
        {
            if (!IPAddress.TryParse(part[..slash], out var baseIp) || baseIp.AddressFamily != AddressFamily.InterNetwork
                || !int.TryParse(part[(slash + 1)..], out var bits) || bits is < 0 or > 32)
            {
                error = $"\"{part}\" isn't an IPv4 subnet like 10.0.0.0/24.";
                return false;
            }
            if (bits < 32 - 12) { error = $"{part} has {1L << (32 - bits)} addresses. Scan a /20 or smaller at a time."; return false; }
            var mask = bits == 0 ? 0u : uint.MaxValue << (32 - bits);
            var net = ToUInt(baseIp) & mask;
            var size = 1u << (32 - bits);
            uint first = net, last = net + size - 1;
            if (bits <= 30) { first++; last--; }
            for (var a = first; a <= last && a >= first; a++) hosts.Add(FromUInt(a).ToString());
            return true;
        }

        // 10.0.0.20-60 or 10.0.0.20-10.0.1.5
        var dash = part.IndexOf('-');
        if (dash > 0 && IPAddress.TryParse(part[..dash], out var from) && from.AddressFamily == AddressFamily.InterNetwork)
        {
            var rest = part[(dash + 1)..];
            uint start = ToUInt(from), end;
            if (byte.TryParse(rest, out var lastOctet)) end = (start & 0xFFFFFF00u) | lastOctet;
            else if (IPAddress.TryParse(rest, out var to) && to.AddressFamily == AddressFamily.InterNetwork) end = ToUInt(to);
            else { error = $"\"{part}\" isn't a range like 10.0.0.20-60."; return false; }
            if (end < start) { error = $"\"{part}\" ends before it starts."; return false; }
            if (end - start >= MaxHosts) { error = $"{part} has {end - start + 1} addresses. Scan {MaxHosts} or fewer at a time."; return false; }
            for (var a = start; a <= end && a >= start; a++) hosts.Add(FromUInt(a).ToString());
            return true;
        }

        if (IPAddress.TryParse(part, out var single))
        {
            hosts.Add(single.ToString());
            return true;
        }
        // A host name: letters, digits, dots and hyphens.
        if (System.Text.RegularExpressions.Regex.IsMatch(part, @"^[A-Za-z0-9]([A-Za-z0-9\-]{0,62})(\.[A-Za-z0-9]([A-Za-z0-9\-]{0,62}))*\.?$"))
        {
            hosts.Add(part.TrimEnd('.').ToLowerInvariant());
            return true;
        }
        error = $"\"{part}\" isn't an address, range or subnet.";
        return false;
    }

    public static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    public static IPAddress FromUInt(uint a) => new([(byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a]);

    /// <summary>Sorts addresses numerically (10.0.0.2 before 10.0.0.10), names after them.</summary>
    public static int CompareHosts(string a, string b)
    {
        var ia = IPAddress.TryParse(a, out var x) && x.AddressFamily == AddressFamily.InterNetwork;
        var ib = IPAddress.TryParse(b, out var y) && y.AddressFamily == AddressFamily.InterNetwork;
        if (ia && ib) return ToUInt(x!).CompareTo(ToUInt(y!));
        if (ia != ib) return ia ? -1 : 1;
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
