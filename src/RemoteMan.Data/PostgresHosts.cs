using Npgsql;

namespace RemoteMan.Data;

/// <summary>
/// The server list of a PostgreSQL connection string. Npgsql takes several servers in "Host", each with or without
/// its own port, IPv6 in brackets, or a Unix socket folder; here every server is one "host:port" entry.
/// </summary>
public static class PostgresHosts
{
    /// <summary>The servers of a connection string as "host:port", in order. A server without a port gets the string's.</summary>
    public static List<string> Entries(NpgsqlConnectionStringBuilder b) =>
        Split(b).Select(h => IsSocket(h) || HasPort(h) ? h : Entry(h, b.Port)).ToList();

    /// <summary>The servers as separate host and port (IPv6 without its brackets).</summary>
    public static IEnumerable<(string Host, int Port)> HostsAndPorts(NpgsqlConnectionStringBuilder b) =>
        Split(b).Select(h => SplitPort(h, b.Port));

    public static string Entry(string host, int port) =>
        host.Contains(':') && !host.StartsWith('[') ? $"[{host}]:{port}" : $"{host}:{port}";

    /// <summary>A Unix socket folder rather than a server on the network.</summary>
    public static bool IsSocket(string host) => host.StartsWith('/');

    public static bool Contains(IEnumerable<string> entries, string entry) => entries.Contains(entry, StringComparer.OrdinalIgnoreCase);

    private static string[] Split(NpgsqlConnectionStringBuilder b) =>
        (b.Host ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // "pg1:5432" or "[::1]:5432", but not a bare IPv6 address.
    private static bool HasPort(string h) => h.StartsWith('[') ? h.Contains("]:") : h.Count(c => c == ':') == 1;

    private static (string Host, int Port) SplitPort(string h, int fallbackPort)
    {
        if (h.StartsWith('[') && h.EndsWith(']')) return (h[1..^1], fallbackPort);
        if (!HasPort(h)) return (h, fallbackPort);
        var i = h.LastIndexOf(':');
        return i > 0 && int.TryParse(h[(i + 1)..], out var port) ? (h[..i].Trim('[', ']'), port) : (h, fallbackPort);
    }
}
