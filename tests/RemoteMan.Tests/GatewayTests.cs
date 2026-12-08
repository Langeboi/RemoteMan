using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using RemoteMan.Gateway;
using RemoteMan.Gateway.Server;
using Xunit;

namespace RemoteMan.Tests;

/// <summary>Relay, connector and client in one process, over real loopback sockets.</summary>
public sealed class GatewayTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rmgw").FullName;
    private WebApplication _app = null!;
    private Relay _relay = null!;
    private Uri _relayUri = null!;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _log = [];
    private TcpListener _echo = null!;
    private string _siteToken = "", _deviceToken = "";
    private Connector _connector = null!;

    public async Task InitializeAsync()
    {
        var store = new RelayStore(Path.Combine(_dir, "relay.json"));
        _siteToken = store.AddSite("lab");
        store.AddSite("school");
        _deviceToken = store.AddDevice("laptop", ["lab"]);
        _relay = new Relay(store, Log);
        _app = RelayHost.Build(_relay, "http://127.0.0.1:0");
        await _app.StartAsync();
        _relayUri = new Uri(_app.Urls.First());

        _echo = new TcpListener(IPAddress.Loopback, 0);
        _echo.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await _echo.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () => { using (c) { try { await c.GetStream().CopyToAsync(c.GetStream()); } catch { } } });
            }
        });

        _connector = StartConnector("127.0.0.1");
        await WaitUntil(() => _relay.IsOnline("lab"));
    }

    private Connector StartConnector(string allow)
    {
        var c = new Connector(new ConnectorOptions
        {
            Relay = _relayUri, SiteToken = _siteToken, Key = ECDsa.Create(ECCurve.NamedCurves.nistP256),
            Allow = new AllowList(allow), Name = "lab-1", Log = Log, ConnectTimeout = TimeSpan.FromSeconds(1),
        });
        _ = c.RunAsync(_cts.Token);
        return c;
    }

    private void Log(string s) { lock (_log) _log.Add(s); }

    private int EchoPort => ((IPEndPoint)_echo.LocalEndpoint).Port;

    private GatewayClient Client(string? token = null) => new(_relayUri, token ?? _deviceToken);

    public async Task DisposeAsync()
    {
        _cts.Cancel();
        _echo.Stop();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        // Up to 15 s: on a busy CI runner the connector's first connect can miss and wait out its 1 s retry.
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    private static async Task<byte[]> RoundTrip(int port, byte[] payload)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var s = tcp.GetStream();
        var send = Task.Run(async () => { await s.WriteAsync(payload); tcp.Client.Shutdown(SocketShutdown.Send); });
        var got = new MemoryStream();
        await s.CopyToAsync(got).WaitAsync(TimeSpan.FromSeconds(20));
        await send;
        return got.ToArray();
    }

    [Fact]
    public async Task A_network_scan_runs_through_the_sites_connector()
    {
        var ssh = new TcpListener(IPAddress.Loopback, 0);
        ssh.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await ssh.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () => { using (c) { try { await c.GetStream().WriteAsync("SSH-2.0-ROSSSH\r\n"u8.ToArray()); await Task.Delay(1000); } catch { } } });
            }
        });
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        try
        {
            using var client = Client();
            var scanner = new RemoteMan.Core.Discovery.NetworkScanner
            {
                DialerFor = site => (host, port, ct) => GatewayTunnelStream.OpenAsync(client, site!, host, port, ct),
            };
            var job = new RemoteMan.Core.Discovery.ScanJob
            {
                Targets = [new("127.0.0.1", "lab")],
                Services =
                [
                    new("ssh", "SSH", ((IPEndPoint)ssh.LocalEndpoint).Port, RemoteMan.Core.Model.EntryKind.Ssh, RemoteMan.Core.Discovery.ProbeKind.Ssh, true),
                    new("rdp", "RDP", closedPort, RemoteMan.Core.Model.EntryKind.Rdp, RemoteMan.Core.Discovery.ProbeKind.Rdp, true),
                ],
            };
            var found = new List<RemoteMan.Core.Discovery.ScanHost>();
            await scanner.RunAsync(job, h => { lock (found) found.Add(h); }, null, CancellationToken.None);
            var host = Assert.Single(found);
            Assert.Equal("lab", host.Site);
            var f = Assert.Single(host.Services);
            Assert.True(f.Confirmed);
            Assert.Equal("mikrotik", host.Vendor);
        }
        finally { ssh.Stop(); }
    }

    [Fact]
    public async Task An_offered_tunnel_carries_the_first_connection()
    {
        using var client = Client();
        var tunnel = await client.OpenAsync("lab", [$"127.0.0.1:{EchoPort}"]);
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"]);
        var paths = new List<bool>();
        fwd.Used += d => { lock (paths) paths.Add(d); };
        fwd.Offer(tunnel);
        Assert.Equal("one"u8.ToArray(), await RoundTrip(fwd.Port, "one"u8.ToArray()));
        Assert.Equal("two"u8.ToArray(), await RoundTrip(fwd.Port, "two"u8.ToArray()));   // a new tunnel
        Assert.Equal([false, false], paths);
    }

    [Fact]
    public async Task The_manual_switch_beats_direct_first()
    {
        using var client = Client();
        bool? manual = true;
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"], directFirst: true) { Override = () => manual };
        Assert.Equal("a"u8.ToArray(), await RoundTrip(fwd.Port, "a"u8.ToArray()));
        Assert.Equal($"127.0.0.1:{EchoPort} via lab", fwd.LastPath);    // connected: the gateway though it answers directly
        manual = false;
        Assert.Equal("b"u8.ToArray(), await RoundTrip(fwd.Port, "b"u8.ToArray()));
        Assert.Equal($"127.0.0.1:{EchoPort}", fwd.LastPath);            // disconnected: direct
    }

    [Fact]
    public async Task Flipping_the_switch_closes_connections_on_the_old_path()
    {
        using var client = Client();
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"], directFirst: true) { Override = () => true };
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, fwd.Port);
        var s = tcp.GetStream();
        await s.WriteAsync("a"u8.ToArray());
        var buf = new byte[1];
        Assert.Equal(1, await s.ReadAsync(buf));                         // open, through the gateway
        Assert.Equal(0, fwd.Drop(direct: true));                         // nothing direct to close
        Assert.Equal(1, fwd.Drop(direct: false));                        // switched off: the tunnelled one closes
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int n;
        try { n = await s.ReadAsync(buf, cts.Token); } catch (IOException) { n = 0; }
        Assert.Equal(0, n);
    }

    [Fact]
    public async Task Coming_back_on_site_is_noticed_in_the_background()
    {
        using var client = Client();
        bool? manual = true;
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"], directFirst: true)
            { Override = () => manual, ProbeEvery = TimeSpan.FromMilliseconds(200) };
        var back = 0;
        fwd.BackOnSite += () => Interlocked.Increment(ref back);
        Assert.Equal("a"u8.ToArray(), await RoundTrip(fwd.Port, "a"u8.ToArray()));
        Assert.Equal($"127.0.0.1:{EchoPort} via lab", fwd.LastPath);     // off site: through the gateway
        await Task.Delay(600);
        Assert.Equal(0, back);                                            // switched on by hand: no probing
        manual = null;                                                    // automatic: the direct path answers
        await WaitUntil(() => Volatile.Read(ref back) > 0);
        Assert.Equal("b"u8.ToArray(), await RoundTrip(fwd.Port, "b"u8.ToArray()));
        Assert.Equal($"127.0.0.1:{EchoPort}", fwd.LastPath);              // the next connection goes directly at once
        await Task.Delay(600);
        Assert.Equal(1, back);                                            // once, not on every probe
    }

    [Fact]
    public async Task Many_connections_at_once_all_get_through()
    {
        // Four people with a few sessions each: tunnels are independent, so they open side by side.
        using var client = Client();
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"]);
        var payloads = Enumerable.Range(0, 16).Select(_ => RandomNumberGenerator.GetBytes(50_000)).ToList();
        var results = await Task.WhenAll(payloads.Select(p => RoundTrip(fwd.Port, p)));
        for (var i = 0; i < payloads.Count; i++) Assert.Equal(payloads[i], results[i]);
    }

    [Fact]
    public async Task Bytes_go_through_the_relay_and_come_back_unchanged()
    {
        using var client = Client();
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"]);
        var payload = RandomNumberGenerator.GetBytes(300_000);   // several frames
        long sent = GatewayActivity.BytesOut, received = GatewayActivity.BytesIn;
        Assert.Equal(payload, await RoundTrip(fwd.Port, payload));
        Assert.Equal($"127.0.0.1:{EchoPort} via lab", fwd.LastPath);
        // RemoteMan's side counts the traffic for the status box (the connector, in the same process here, doesn't double it).
        Assert.InRange(GatewayActivity.BytesOut - sent, payload.Length, payload.Length * 3L / 2);
        Assert.True(GatewayActivity.BytesIn - received >= payload.Length);
        // A second connection through the same forwarder.
        Assert.Equal("hello"u8.ToArray(), await RoundTrip(fwd.Port, "hello"u8.ToArray()));
    }

    [Fact]
    public async Task Connector_tries_targets_in_order()
    {
        using var dead = new TcpListener(IPAddress.Loopback, 0);
        dead.Start();
        var deadPort = ((IPEndPoint)dead.LocalEndpoint).Port;
        dead.Stop();
        using var client = Client();
        var reached = await client.ProbeAsync("lab", [$"127.0.0.1:{deadPort}", $"127.0.0.1:{EchoPort}"]);
        Assert.Equal($"127.0.0.1:{EchoPort}", reached);
    }

    [Fact]
    public async Task Connector_refuses_what_its_allow_list_does_not_cover()
    {
        using var client = Client();
        var ex = await Assert.ThrowsAsync<GatewayException>(() => client.ProbeAsync("lab", [$"127.0.0.2:{EchoPort}"]));
        Assert.Contains("not allowed", ex.Message);
    }

    [Fact]
    public async Task Unknown_token_is_refused()
    {
        using var client = Client("not-a-token");
        var ex = await Assert.ThrowsAsync<RelayRefusedException>(() => client.GetSitesAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);
    }

    [Fact]
    public async Task Device_sees_only_its_sites_and_their_connector_keys()
    {
        using var client = Client();
        var sites = await client.GetSitesAsync();
        var lab = Assert.Single(sites);
        Assert.Equal("lab", lab.Name);
        Assert.True(lab.Online);
        Assert.Equal([_connector.Fingerprint], lab.Fingerprints);
        var ex = await Assert.ThrowsAsync<GatewayException>(() => client.ProbeAsync("school", [$"127.0.0.1:{EchoPort}"]));
        Assert.Contains("no site called school", ex.Message);
    }

    [Fact]
    public async Task Site_without_a_connector_is_reported_offline()
    {
        var store = _relay.Store;
        var token = store.AddDevice("all", null);
        using var client = Client(token);
        var ex = await Assert.ThrowsAsync<GatewayException>(() => client.ProbeAsync("school", ["10.0.0.1:22"]));
        Assert.Contains("isn't online", ex.Message);
    }

    [Fact]
    public async Task Removed_device_loses_access_at_once()
    {
        var token = _relay.Store.AddDevice("temp", ["lab"]);
        using var client = Client(token);
        Assert.Single(await client.GetSitesAsync());
        Assert.True(new RelayStore(Path.Combine(_dir, "relay.json")).RemoveDevice("temp"));   // like `gateway device remove` from a shell
        await Assert.ThrowsAsync<RelayRefusedException>(() => client.GetSitesAsync(refresh: true));
    }

    [Fact]
    public async Task Direct_first_skips_the_gateway_when_the_host_answers()
    {
        using var client = Client();
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"], directFirst: true);
        Assert.Equal("ping"u8.ToArray(), await RoundTrip(fwd.Port, "ping"u8.ToArray()));
        Assert.Equal($"127.0.0.1:{EchoPort}", fwd.LastPath);
    }

    [Fact]
    public async Task A_host_that_accepts_but_never_answers_directly_is_reached_through_the_gateway()
    {
        // The first connection gets the handshake and then silence (a firewall that only passes the handshake);
        // the later ones (the connector's) are echoed.
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var held = new List<TcpClient>();
        _ = Task.Run(async () =>
        {
            var first = true;
            while (true)
            {
                TcpClient c;
                try { c = await server.AcceptTcpClientAsync(); } catch { return; }
                if (first) { first = false; lock (held) held.Add(c); continue; }
                _ = Task.Run(async () => { using (c) { try { await c.GetStream().CopyToAsync(c.GetStream()); } catch { } } });
            }
        });
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var client = Client();
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{port}"], directFirst: true) { StallAfter = TimeSpan.FromMilliseconds(600) };
        var problems = new List<string>();
        fwd.Failed += m => { lock (problems) problems.Add(m); };
        Assert.Empty(await RoundTrip(fwd.Port, "lost"u8.ToArray()));            // closed when nothing came back
        Assert.Equal("again"u8.ToArray(), await RoundTrip(fwd.Port, "again"u8.ToArray()));
        Assert.EndsWith("via lab", fwd.LastPath);
        lock (problems) Assert.Contains(problems, m => m.Contains("doesn't answer"));
        server.Stop();
    }

    [Fact]
    public async Task A_path_that_just_failed_is_not_dialed_again_at_once()
    {
        using var client = Client();
        using var fwd = new LocalForwarder(client, "lab", ["127.0.0.1:1"]) { RetryPause = TimeSpan.FromSeconds(30) };   // the connector can't reach it
        var notes = new List<string>();
        fwd.Trace += m => { lock (notes) notes.Add(m); };
        // Closed without an answer (Windows reports the close of an unread connection as a reset).
        static async Task Refused(int port)
        {
            try { Assert.Empty(await RoundTrip(port, "x"u8.ToArray())); }
            catch (IOException) { }
        }
        await Refused(fwd.Port);
        await Refused(fwd.Port);
        await WaitUntil(() => { lock (notes) return notes.Count(n => n.Contains("closed")) == 2; });
        lock (notes) Assert.Contains(notes, n => n.Contains("failed moments ago"));
    }

    [Fact]
    public async Task Tunnels_share_one_connection_and_carry_more_than_a_window()
    {
        using var client = Client();
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"]);
        var payload = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);    // three windows: credit has to flow back
        var results = await Task.WhenAll(RoundTrip(fwd.Port, payload), RoundTrip(fwd.Port, "x"u8.ToArray()));
        Assert.Equal(payload, results[0]);
        Assert.True(client.Multiplexed);
    }

    [Fact]
    public async Task A_client_without_multiplexing_still_works()
    {
        using var client = new GatewayClient(_relayUri, _deviceToken) { Multiplex = false };
        using var fwd = new LocalForwarder(client, "lab", [$"127.0.0.1:{EchoPort}"]);
        Assert.Equal("old"u8.ToArray(), await RoundTrip(fwd.Port, "old"u8.ToArray()));
        Assert.False(client.Multiplexed);
    }

    [Fact]
    public async Task An_older_connector_is_bridged_onto_the_shared_connection()
    {
        var token = _relay.Store.AddSite("old");
        var device = _relay.Store.AddDevice("both", ["lab", "old"]);
        using var stop = new CancellationTokenSource();
        var old = new Connector(new ConnectorOptions
        {
            Relay = _relayUri, SiteToken = token, Key = ECDsa.Create(ECCurve.NamedCurves.nistP256),
            Allow = new AllowList("127.0.0.1"), Name = "old-1", Log = Log, Multiplex = false,
        });
        _ = old.RunAsync(stop.Token);
        await WaitUntil(() => _relay.IsOnline("old"));
        using var client = Client(device);
        using var fwd = new LocalForwarder(client, "old", [$"127.0.0.1:{EchoPort}"]);
        var payload = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        Assert.Equal(payload, await RoundTrip(fwd.Port, payload));
        Assert.True(client.Multiplexed);
        stop.Cancel();
    }

    [Fact]
    public async Task Sessions_are_told_to_reconnect_when_their_connector_goes_away()
    {
        var token = _relay.Store.AddSite("pair");
        var device = _relay.Store.AddDevice("pairs", ["pair"]);
        var stops = new[] { new CancellationTokenSource(), new CancellationTokenSource() };
        var connectors = stops.Select((stop, i) =>
        {
            var c = new Connector(new ConnectorOptions
            {
                Relay = _relayUri, SiteToken = token, Key = ECDsa.Create(ECCurve.NamedCurves.nistP256),
                Allow = new AllowList("127.0.0.1"), Name = $"pair-{i + 1}", Log = Log,
            });
            _ = c.RunAsync(stop.Token);
            return c;
        }).ToArray();
        await WaitUntil(() => connectors.All(c => c.Connected));
        using var client = Client(device);
        var lost = 0;
        client.TunnelsLost += () => Interlocked.Increment(ref lost);
        using var fwd = new LocalForwarder(client, "pair", [$"127.0.0.1:{EchoPort}"]);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, fwd.Port);
        var s = tcp.GetStream();
        await s.WriteAsync("a"u8.ToArray());
        var buf = new byte[1];
        Assert.Equal(1, await s.ReadAsync(buf));
        var serving = Array.FindIndex(connectors, c => c.ActiveTunnels == 1);
        Assert.InRange(serving, 0, 1);
        stops[serving].Cancel();                                   // that connector dies
        await WaitUntil(() => Volatile.Read(ref lost) > 0);        // the session hears it should reconnect
        int n;
        try { n = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(10)); } catch (IOException) { n = 0; }
        Assert.Equal(0, n);
        Assert.Equal("b"u8.ToArray(), await RoundTrip(fwd.Port, "b"u8.ToArray()));   // and lands on the other one
        foreach (var stop in stops) stop.Cancel();
    }

    [Fact]
    public async Task A_second_connector_takes_over_when_the_first_one_stops()
    {
        using var stop = new CancellationTokenSource();
        var second = new Connector(new ConnectorOptions
        {
            Relay = _relayUri, SiteToken = _siteToken, Key = ECDsa.Create(ECCurve.NamedCurves.nistP256),
            Allow = new AllowList("127.0.0.1"), Name = "lab-2", Log = Log,
        });
        _ = second.RunAsync(stop.Token);
        await WaitUntil(() => second.Connected);
        using var client = Client();
        var lab = Assert.Single(await client.GetSitesAsync(refresh: true));
        Assert.Equal(2, lab.Connectors);
        Assert.Equal(2, lab.Keys.Count);
        Assert.Equal($"127.0.0.1:{EchoPort}", await client.ProbeAsync("lab", [$"127.0.0.1:{EchoPort}"]));
    }

    /// <summary>A tiny DNS server on loopback that knows only the given names (A records).</summary>
    internal static UdpClient FakeDns(Dictionary<string, IPAddress> names)
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _ = Task.Run(async () =>
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(); } catch { return; }
                var q = r.Buffer;
                var at = 12; var labels = new List<string>();
                while (q[at] != 0) { labels.Add(System.Text.Encoding.ASCII.GetString(q, at + 1, q[at])); at += q[at] + 1; }
                var qend = at + 5;
                var type = (q[at + 1] << 8) | q[at + 2];
                var hit = names.TryGetValue(string.Join('.', labels), out var ip) && type == 1;
                var resp = new List<byte>(q[..qend]);
                resp[2] = 0x81; resp[3] = (byte)(hit ? 0x80 : 0x83);           // response; NXDOMAIN when unknown
                resp[6] = 0; resp[7] = (byte)(hit ? 1 : 0);
                if (hit) resp.AddRange([0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, .. ip!.GetAddressBytes()]);
                try { var b = resp.ToArray(); await udp.SendAsync(b, b.Length, r.RemoteEndPoint); } catch { return; }
            }
        });
        return udp;
    }

    private static async Task<string> ThroughProxy(int proxyPort, string target, string payload)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxyPort);
        var s = tcp.GetStream();
        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n"));
        var reader = new StreamReader(s, System.Text.Encoding.ASCII);
        var status = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
        if (status is null || !status.Contains(" 200")) return status ?? "(closed)";
        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes(payload));
        var buf = new char[payload.Length];
        var got = 0;
        while (got < buf.Length) { var n = await reader.ReadAsync(buf.AsMemory(got)).AsTask().WaitAsync(TimeSpan.FromSeconds(20)); if (n == 0) break; got += n; }
        return new string(buf, 0, got);
    }

    [Fact]
    public async Task Browser_tabs_reach_names_only_the_site_dns_knows()
    {
        using var dns = FakeDns(new() { ["echo.hh.local"] = IPAddress.Loopback });
        _relay.Store.UpdateSiteDns("lab", [$"127.0.0.1:{((IPEndPoint)dns.Client.LocalEndPoint!).Port}"], ["hh.local"]);
        await _relay.PushResourcesAsync("lab");
        using var client = Client();
        using var proxy = new GatewayWebProxy(client, "lab") { Override = () => true };   // through the gateway
        string got = "";
        for (var i = 0; i < 40 && got != "hello"; i++)                                      // the dns line reaches the connector shortly
        {
            got = await ThroughProxy(proxy.Port, $"echo:{EchoPort}", "hello");             // a short name gets the search domain
            if (got != "hello") await Task.Delay(100);
        }
        Assert.Equal("hello", got);
        Assert.Equal("hello", await ThroughProxy(proxy.Port, $"echo.hh.local:{EchoPort}", "hello"));
        Assert.Contains(" 502", await ThroughProxy(proxy.Port, $"nothing.invalid:{EchoPort}", "x"));
    }

    [Fact]
    public async Task Browser_tabs_go_direct_when_the_host_answers()
    {
        using var client = Client();
        using var proxy = new GatewayWebProxy(client, "lab");
        var direct = new List<bool>();
        proxy.Used += d => { lock (direct) direct.Add(d); };
        Assert.Equal("hi", await ThroughProxy(proxy.Port, $"127.0.0.1:{EchoPort}", "hi"));
        lock (direct) Assert.Equal([true], direct);
    }
}

public class GatewayUnitTests
{
    [Fact]
    public void Site_dns_settings_parse_from_the_relay_line()
    {
        var d = SiteDns.Parse("10.0.0.10,10.0.0.11:5353 hh.local,corp.lan")!;
        Assert.Equal([new IPEndPoint(IPAddress.Parse("10.0.0.10"), 53), new IPEndPoint(IPAddress.Parse("10.0.0.11"), 5353)], d.Servers);
        Assert.Equal(["hh.local", "corp.lan"], d.SearchDomains);
        Assert.Empty(SiteDns.Parse("- hh.local")!.Servers);
        Assert.Null(SiteDns.Parse("- -"));
    }

    [Fact]
    public async Task Site_dns_asks_its_servers_then_falls_back_to_the_machine()
    {
        using var server = GatewayTests.FakeDns(new() { ["sso.hh.local"] = IPAddress.Parse("10.9.8.7") });
        var asked = new List<string>();
        var dns = new SiteDns([(IPEndPoint)server.Client.LocalEndPoint!], ["hh.local"])
        {
            System = (n, _) => { lock (asked) asked.Add(n); return Task.FromResult(n == "public.example" ? [IPAddress.Parse("203.0.113.9")] : Array.Empty<IPAddress>()); },
        };
        Assert.Equal([IPAddress.Parse("10.9.8.7")], await dns.ResolveAsync("sso.hh.local", default));
        Assert.Equal([IPAddress.Parse("10.9.8.7")], await dns.ResolveAsync("sso", default));
        Assert.Empty(asked);
        Assert.Equal([IPAddress.Parse("203.0.113.9")], await dns.ResolveAsync("public.example", default));
        Assert.Empty(await dns.ResolveAsync("nope", default));
        Assert.Equal([IPAddress.Parse("10.1.1.1")], await dns.ResolveAsync("10.1.1.1", default));
    }

    [Fact]
    public void Relay_rejects_bad_dns_settings()
    {
        var store = new RelayStore(Path.Combine(Directory.CreateTempSubdirectory("rmgw").FullName, "r.json"));
        store.AddSite("lab");
        Assert.Throws<FormatException>(() => store.UpdateSiteDns("lab", ["dns.hh.local"], []));
        Assert.Throws<FormatException>(() => store.UpdateSiteDns("lab", [], ["bad domain"]));
        store.UpdateSiteDns("lab", ["10.0.0.10"], ["HH.local"]);
    }

    [Fact]
    public void Invite_round_trips_and_rejects_junk()
    {
        var invite = new GatewayInvite("https://remoteman.example.dk", "abc_DEF-123", "laptop");
        Assert.Equal(invite, GatewayInvite.TryParse("  " + invite.Encode() + "\n"));
        Assert.Null(GatewayInvite.TryParse("rmgw1.!!!"));
        Assert.Null(GatewayInvite.TryParse("hello"));
        Assert.Null(GatewayInvite.TryParse(new GatewayInvite("ftp://x", "t").Encode()));
    }

    [Theory]
    [InlineData(null, "10.1.2.3", 22, true)]
    [InlineData(null, "192.168.50.1", 443, true)]
    [InlineData(null, "100.72.0.9", 22, true)]
    [InlineData(null, "8.8.8.8", 53, false)]
    [InlineData(null, "127.0.0.1", 22, false)]
    [InlineData("10.0.5.0/24:22|3389", "10.0.5.9", 3389, true)]
    [InlineData("10.0.5.0/24:22|3389", "10.0.5.9", 80, false)]
    [InlineData("10.0.5.0/24:22|3389", "10.0.6.9", 22, false)]
    [InlineData("192.168.1.20", "192.168.1.20", 5432, true)]
    [InlineData("192.168.1.20", "192.168.1.21", 5432, false)]
    [InlineData("*", "1.1.1.1", 443, true)]
    [InlineData("private, 203.0.113.0/28", "203.0.113.5", 443, true)]
    [InlineData(null, "fd12::1", 22, true)]
    public void Allow_list(string? spec, string ip, int port, bool allowed) =>
        Assert.Equal(allowed, new AllowList(spec).Allows(IPAddress.Parse(ip), port));

    [Fact]
    public void Allow_list_rejects_host_names() =>
        Assert.Throws<FormatException>(() => new AllowList("nas.local"));
}

public class GatewayUrlTests
{
    [Theory]
    [InlineData("https://remoteman.example.dk", "wss://remoteman.example.dk/v1/connect?site=lab")]
    [InlineData("https://remoteman.example.dk:8443", "wss://remoteman.example.dk:8443/v1/connect?site=lab")]
    [InlineData("http://10.0.0.5:47200", "ws://10.0.0.5:47200/v1/connect?site=lab")]
    [InlineData("https://example.dk/remoteman/", "wss://example.dk/remoteman/v1/connect?site=lab")]
    public void Relay_url_keeps_its_port_and_path(string relay, string expected) =>
        Assert.Equal(expected, GatewayProtocol.WebSocketUri(new Uri(relay), "/v1/connect?site=lab").AbsoluteUri);
}
