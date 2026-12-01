using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteMan.Gateway;

/// <summary>
/// Name lookups on a connector with the site's DNS settings from the relay: its DNS servers are asked first
/// (A and AAAA over UDP), short names get the search domains, and the machine's own DNS is the fallback.
/// </summary>
public sealed class SiteDns
{
    public SiteDns(IReadOnlyList<IPEndPoint> servers, IReadOnlyList<string> searchDomains)
    {
        Servers = servers;
        SearchDomains = searchDomains;
    }

    public IReadOnlyList<IPEndPoint> Servers { get; }
    public IReadOnlyList<string> SearchDomains { get; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>The machine's own lookup (replaceable in tests).</summary>
    public Func<string, CancellationToken, Task<IPAddress[]>> System { get; init; } = (n, ct) => Dns.GetHostAddressesAsync(n, ct);

    /// <summary>Parses the relay's "dns &lt;servers|-&gt; &lt;domains|-&gt;" line (without "dns "). Null for none.</summary>
    public static SiteDns? Parse(string spec)
    {
        var parts = spec.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        static IEnumerable<string> Items(string? p) => p is null or "-" ? [] : p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var servers = Items(parts.ElementAtOrDefault(0)).Select(Server).OfType<IPEndPoint>().ToList();
        var domains = Items(parts.ElementAtOrDefault(1)).Select(x => x.Trim('.')).Where(x => x.Length > 0).ToList();
        return servers.Count == 0 && domains.Count == 0 ? null : new SiteDns(servers, domains);
    }

    /// <summary>"10.0.0.10" (port 53) or "10.0.0.10:5353"; null when it's neither.</summary>
    public static IPEndPoint? Server(string text) =>
        IPAddress.TryParse(text, out var a) ? new IPEndPoint(a, 53)
        : IPEndPoint.TryParse(text, out var ep) && ep.Port > 0 ? ep : null;

    public override string ToString() =>
        $"servers {(Servers.Count > 0 ? string.Join(", ", Servers) : "(this machine's)")}; search {(SearchDomains.Count > 0 ? string.Join(", ", SearchDomains) : "(none)")}";

    /// <summary>The addresses for <paramref name="host"/>, or none.</summary>
    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        host = host.TrimEnd('.');
        // A short name tries the search domains first; a dotted one tries itself first, then with them.
        var names = host.Contains('.')
            ? [host, .. SearchDomains.Select(d => $"{host}.{d}")]
            : SearchDomains.Select(d => $"{host}.{d}").Append(host).ToList();
        foreach (var name in names)
        {
            foreach (var server in Servers)
            {
                var found = await QueryAsync(server, name, ct);
                if (found.Length > 0) return found;
            }
        }
        foreach (var name in names)
        {
            try
            {
                var found = await System(name, ct);
                if (found.Length > 0) return found;
            }
            catch (SocketException) { }
        }
        return [];
    }

    private async Task<IPAddress[]> QueryAsync(IPEndPoint server, string name, CancellationToken ct)
    {
        var a = Query(server, name, 1, ct);
        var aaaa = Query(server, name, 28, ct);
        var all = await Task.WhenAll(a, aaaa);
        return [.. all[0], .. all[1]];
    }

    /// <summary>One question over UDP. Empty on no answer, an error or a timeout.</summary>
    private async Task<IPAddress[]> Query(IPEndPoint server, string name, ushort type, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try
        {
            using var udp = new UdpClient(server.AddressFamily);
            var id = (ushort)Random.Shared.Next(ushort.MaxValue);
            var q = BuildQuery(id, name, type);
            await udp.SendAsync(q, server, cts.Token);
            while (true)
            {
                var r = await udp.ReceiveAsync(cts.Token);
                if (r.Buffer.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(r.Buffer) == id) return ParseAnswers(r.Buffer);
            }
        }
        catch (Exception ex) when ((ex is OperationCanceledException or SocketException or IndexOutOfRangeException or ArgumentException) && !ct.IsCancellationRequested)
        {
            return [];
        }
    }

    internal static byte[] BuildQuery(ushort id, string name, ushort type)
    {
        var ms = new MemoryStream();
        Span<byte> h = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(h, id);
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], 0x0100);   // standard query, recursion desired
        BinaryPrimitives.WriteUInt16BigEndian(h[4..], 1);        // one question
        ms.Write(h);
        foreach (var label in name.Split('.'))
        {
            var b = Encoding.ASCII.GetBytes(label);
            if (b.Length is 0 or > 63) throw new ArgumentException("Bad name.");
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }
        ms.WriteByte(0);
        Span<byte> t = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(t, type);
        BinaryPrimitives.WriteUInt16BigEndian(t[2..], 1);         // IN
        ms.Write(t);
        return ms.ToArray();
    }

    /// <summary>The A and AAAA records in a response's answer section (CNAME chains come with them from a recursive server).</summary>
    internal static IPAddress[] ParseAnswers(byte[] m)
    {
        if (m.Length < 12 || (m[3] & 0x0F) != 0) return [];        // RCODE: anything but "no error" means none
        int qd = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(4)), an = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(6));
        var at = 12;
        for (var i = 0; i < qd; i++) { at = SkipName(m, at) + 4; }
        var found = new List<IPAddress>();
        for (var i = 0; i < an && at < m.Length; i++)
        {
            at = SkipName(m, at);
            var type = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(at));
            var len = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(at + 8));
            var data = at + 10;
            if (data + len > m.Length) break;
            if (type == 1 && len == 4 || type == 28 && len == 16) found.Add(new IPAddress(m.AsSpan(data, len)));
            at = data + len;
        }
        return [.. found];
    }

    private static int SkipName(byte[] m, int at)
    {
        while (true)
        {
            var len = m[at];
            if (len == 0) return at + 1;
            if ((len & 0xC0) == 0xC0) return at + 2;               // a pointer ends the name
            at += len + 1;
        }
    }
}
