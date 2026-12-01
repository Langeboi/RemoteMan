using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteMan.Gateway;

/// <summary>
/// An HTTP proxy on 127.0.0.1 for browser tabs whose entry uses a gateway site. The browser keeps the real URL
/// (https://pve.hh.local:8006, so certificates and cookies match), and every host it asks for, including ones a
/// page redirects to such as an SSO server, is reached directly when this PC can, else through the site, where
/// the connector looks the name up on its own network. Internal names resolve without touching this PC's DNS.
/// <para>
/// Handles CONNECT (HTTPS, WebSockets) and plain-HTTP requests in absolute form (sent with "Connection: close",
/// so a reused proxy connection can't carry a request to another host down the wrong tunnel).
/// </para>
/// </summary>
public sealed class GatewayWebProxy : IDisposable
{
    private readonly GatewayClient _client;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public GatewayWebProxy(GatewayClient client, string site)
    {
        _client = client;
        Site = site;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public string Site { get; }
    public int Port { get; }
    public TimeSpan DirectTimeout { get; init; } = TimeSpan.FromMilliseconds(1500);
    /// <summary>The manual switch: true = always the gateway, false = directly only, null = automatic.</summary>
    public Func<bool?>? Override { get; set; }
    /// <summary>This PC is known to be off-site: try the site first (and directly only when it can't help).</summary>
    public Func<bool>? PreferGateway { get; set; }
    /// <summary>A connection went through: true when directly.</summary>
    public event Action<bool>? Used;
    /// <summary>A host couldn't be reached either way (the page shows the reason too).</summary>
    public event Action<string>? Failed;

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            c.NoDelay = true;
            _ = Task.Run(() => ServeAsync(c));
        }
    }

    private async Task ServeAsync(TcpClient local)
    {
        using (local)
        {
            var ct = _cts.Token;
            var stream = local.GetStream();
            try
            {
                if (await ReadHeadAsync(stream, ct) is not var (head, extra)) return;
                var text = Encoding.Latin1.GetString(head);
                var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                var parts = text[..lineEnd].Split(' ');
                if (parts.Length != 3) { await RespondAsync(stream, 400, "Bad request", ct); return; }
                var (method, target, version) = (parts[0], parts[1], parts[2]);

                string host; int port; byte[] first;
                if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (GatewayProtocol.ParseTarget(target) is not var (h, p)) { await RespondAsync(stream, 400, "Bad CONNECT target", ct); return; }
                    (host, port, first) = (h, p, extra);
                }
                else
                {
                    if (!Uri.TryCreate(target, UriKind.Absolute, out var u) || u.Scheme != "http") { await RespondAsync(stream, 400, "Only absolute http:// requests", ct); return; }
                    (host, port) = (u.IdnHost, u.Port);
                    first = [.. Encoding.Latin1.GetBytes(Rewrite(text, method, u.PathAndQuery, version)), .. extra];
                }

                var (remote, error) = await DialAsync(host, port, ct);
                if (remote is null)
                {
                    Failed?.Invoke(error ?? $"{host}:{port} can't be reached");
                    await RespondAsync(stream, 502, error ?? "Can't reach the host", ct);
                    return;
                }
                using (remote)
                {
                    if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);
                    await remote.RunAsync(stream, first, ct);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>The request line in origin form, without proxy headers, and closing after the response.</summary>
    private static string Rewrite(string head, string method, string path, string version)
    {
        var lines = head.Split("\r\n").Skip(1).Where(l => l.Length > 0
            && !l.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
            && !l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)
            && !l.StartsWith("Keep-Alive:", StringComparison.OrdinalIgnoreCase));
        return $"{method} {path} {version}\r\n{string.Join("\r\n", lines)}\r\nConnection: close\r\n\r\n";
    }

    private interface IRemote : IDisposable
    {
        Task RunAsync(NetworkStream local, byte[] first, CancellationToken ct);
    }

    private sealed class DirectRemote(TcpClient tcp) : IRemote
    {
        public async Task RunAsync(NetworkStream local, byte[] first, CancellationToken ct)
        {
            var remote = tcp.GetStream();
            if (first.Length > 0) await remote.WriteAsync(first, ct);
            static async Task OneWay(NetworkStream from, NetworkStream to, CancellationToken ct)
            {
                try { await from.CopyToAsync(to, ct); } catch { }
                try { to.Socket.Shutdown(SocketShutdown.Send); } catch { }
            }
            await Task.WhenAll(OneWay(local, remote, ct), OneWay(remote, local, ct));
        }

        public void Dispose() => tcp.Dispose();
    }

    private sealed class TunnelRemote(GatewayTunnel tunnel) : IRemote
    {
        public async Task RunAsync(NetworkStream local, byte[] first, CancellationToken ct)
        {
            if (first.Length > 0) await tunnel.Channel.SendAsync(first, ct);
            await tunnel.PumpAsync(local, ct);
        }

        public void Dispose() => tunnel.Dispose();
    }

    // Hosts that went one way recently (a public CDN directly while off-site), so the next request doesn't try the
    // other way first again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, bool Direct)> _hosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The network changed: forget which way each host went.</summary>
    public void ForgetPaths() => _hosts.Clear();

    private async Task<(IRemote? Remote, string? Error)> DialAsync(string host, int port, CancellationToken ct)
    {
        var key = $"{host}:{port}";
        var (remote, error) = await DialOnceAsync(host, port, _hosts.TryGetValue(key, out var h) && DateTime.UtcNow - h.At < TimeSpan.FromMinutes(10) ? h.Direct : null, ct);
        if (remote is not null) _hosts[key] = (DateTime.UtcNow, remote is DirectRemote);
        return (remote, error);
    }

    private async Task<(IRemote? Remote, string? Error)> DialOnceAsync(string host, int port, bool? lastDirect, CancellationToken ct)
    {
        var manual = Override?.Invoke();
        if (manual == false)
            return await DirectAsync(host, port, TimeSpan.FromSeconds(10), ct) is { } only ? (only, null)
                : (null, $"{host}:{port} doesn't answer directly (the gateway is switched off)");
        var gatewayFirst = manual == true || (lastDirect is { } d ? !d : PreferGateway?.Invoke() ?? false);
        string? gatewayError = null;
        if (gatewayFirst)
        {
            (var t, gatewayError) = await GatewayAsync(host, port, ct);
            if (t is not null) return (t, null);
            if (manual == true) return (null, gatewayError);
        }
        // Directly: a public host, or an internal one while on site. A name this PC can't look up fails fast.
        if (await DirectAsync(host, port, DirectTimeout, ct) is { } direct) return (direct, null);
        if (!gatewayFirst)
        {
            (var t, gatewayError) = await GatewayAsync(host, port, ct);
            if (t is not null) return (t, null);
        }
        return (null, gatewayError);
    }

    private async Task<IRemote?> DirectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token);
            Used?.Invoke(true);
            return new DirectRemote(tcp);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            tcp.Dispose();
            return null;
        }
    }

    private async Task<(IRemote?, string?)> GatewayAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            var tunnel = await _client.OpenAsync(Site, [GatewayProtocol.FormatTarget(host, port)], ct);
            Used?.Invoke(false);
            return (new TunnelRemote(tunnel), null);
        }
        catch (Exception ex) when (ex is GatewayException or RelayRefusedException)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>The request head (up to the blank line) and whatever arrived after it.</summary>
    private static async Task<(byte[] Head, byte[] Extra)?> ReadHeadAsync(NetworkStream s, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        var n = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        while (n < buf.Length)
        {
            var r = await s.ReadAsync(buf.AsMemory(n), cts.Token);
            if (r == 0) return null;
            n += r;
            var end = buf.AsSpan(0, n).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return (buf[..(end + 4)], buf[(end + 4)..n]);
        }
        return null;
    }

    private static async Task RespondAsync(NetworkStream s, int status, string message, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes($"RemoteMan gateway: {message}\n");
        var head = $"HTTP/1.1 {status} {(status == 502 ? "Bad Gateway" : "Bad Request")}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        byte[] all = [.. Encoding.ASCII.GetBytes(head), .. body];
        try { await s.WriteAsync(all, ct); } catch { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
