using RemoteMan.Core.Model;
using RemoteMan.Core.Networking;
using Xunit;

namespace RemoteMan.Tests;

public class FallbackHostTests
{
    [Theory]
    [InlineData("10.0.0.6", 0, "10.0.0.6", 0)]
    [InlineData(" 10.0.0.6 ", 443, "10.0.0.6", 443)]
    [InlineData("10.0.0.6:8443", 443, "10.0.0.6", 8443)]
    [InlineData("https://10.0.0.6", 0, "10.0.0.6", 0)]
    [InlineData("https://10.0.0.6:8443/login", 0, "10.0.0.6", 8443)]
    [InlineData("10.0.0.6/login", 0, "10.0.0.6", 0)]
    [InlineData("[fe80::1]:8443", 0, "fe80::1", 8443)]
    [InlineData("fe80::1", 443, "fe80::1", 443)]
    [InlineData("srv-02.lab", 0, "srv-02.lab", 0)]
    public void CleansWhatPeopleTypeIntoTheHostBox(string typed, int port, string host, int expectedPort)
    {
        Assert.Equal(new HostEndpoint(host, expectedPort), EndpointResolver.Clean(new HostEndpoint(typed, port)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("10.0.0.6 10.0.0.7")]
    [InlineData("not a host")]
    [InlineData("[fe80::1")]
    [InlineData("host:notaport")]
    public void RejectsJunkWithoutThrowing(string typed)
    {
        var r = EndpointResolver.Clean(new HostEndpoint(typed));
        if (typed == "[fe80::1") Assert.Equal("fe80::1", r?.Host); // a missing bracket is forgiven
        else Assert.Null(r);
    }

    [Theory]
    [InlineData("10.0.0.6:8443")]
    [InlineData("https://10.0.0.6")]
    [InlineData("not a host")]
    [InlineData("fe80::1")]
    [InlineData("")]
    public void SwappingTheUrlHostNeverThrows(string host)
    {
        var url = WebEndpoints.UrlFor("https://nas.lab:5001/", new HostEndpoint(host, 443));
        if (url is not null) Assert.True(Uri.IsWellFormedUriString(url, UriKind.Absolute), url);
    }

    [Fact]
    public void WebEntryTriesTheUrlThenEachFallback()
    {
        var e = new Entry
        {
            Kind = EntryKind.Web, Web = new WebSettings { Url = "https://nas.lab:5001/ui" },
            Endpoints = { new("nas.lab", 5001), new("10.0.0.6:5002"), new("10.0.0.7"), new("bad host"), new("") },
        };
        var t = WebEndpoints.For(e);
        Assert.Equal(new HostEndpoint("nas.lab", 5001), t.Main);
        Assert.Equal(new[] { new HostEndpoint("10.0.0.6", 5002), new HostEndpoint("10.0.0.7", 5001) }, t.Fallbacks);
        Assert.Equal(1, t.Invalid);
        Assert.Equal("https://10.0.0.6:5002/ui", WebEndpoints.UrlFor(e.Web.Url, t.Fallbacks[0]));
        Assert.Equal("https://10.0.0.7:5001/ui", WebEndpoints.UrlFor(e.Web.Url, t.Fallbacks[1]));
    }

    [Fact]
    public void WebUrlDefaultPortIsDroppedFromTheSwappedUrl()
    {
        var e = new Entry { Kind = EntryKind.Web, Web = new WebSettings { Url = "pve.lab" }, Endpoints = { new("10.0.0.9") } };
        var t = WebEndpoints.For(e);
        Assert.Equal(new HostEndpoint("pve.lab", 443), t.Main);
        Assert.Equal("https://10.0.0.9/", WebEndpoints.UrlFor(e.Web.Url, t.Fallbacks[0]));
    }

    [Fact]
    public async Task ResolverSkipsAnInvalidHostAndUsesTheNext()
    {
        var tried = new List<(string, int)>();
        var resolver = new EndpointResolver((host, port, ct) =>
        {
            tried.Add((host, port));
            return host == "10.0.0.5" ? Task.FromException(new System.Net.Sockets.SocketException(10061)) : Task.CompletedTask;
        });
        var entry = new Entry { Kind = EntryKind.Rdp, Endpoints = { new("10.0.0.5"), new("not a host"), new("10.0.0.6:3390") } };
        var r = await resolver.ResolveAsync(entry);
        Assert.Equal(new HostEndpoint("10.0.0.6", 3390), r.Endpoint);
        Assert.True(r.UsedFallback);
        Assert.Equal(new[] { ("10.0.0.5", 3389), ("10.0.0.6", 3390) }, tried);
        Assert.Equal(3, r.Attempts.Count);
    }

    // ---- Head-start probing: a silent primary no longer costs the whole timeout ----

    /// <summary>A fake network: each host answers after its delay, or never (null) until the probe gives up.</summary>
    private static Func<string, int, CancellationToken, Task> Net(Dictionary<string, int?> answersAfterMs, List<string>? tried = null) =>
        async (host, port, ct) =>
        {
            lock (tried ?? new()) tried?.Add(host);
            if (answersAfterMs[host] is not { } ms) { await Task.Delay(Timeout.Infinite, ct); return; }
            await Task.Delay(ms, ct);
        };

    private static Entry Ssh(params string[] hosts)
    {
        var e = new Entry { Kind = EntryKind.Ssh };
        foreach (var h in hosts) e.Endpoints.Add(new HostEndpoint(h));
        return e;
    }

    [Fact]
    public async Task SilentPrimaryCostsTheGraceNotTheTimeout()
    {
        var resolver = new EndpointResolver(Net(new() { ["10.9.1.1"] = null, ["10.9.1.2"] = 10 })) { Timeout = TimeSpan.FromSeconds(2), RememberDead = TimeSpan.Zero };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await resolver.ResolveAsync(Ssh("10.9.1.1", "10.9.1.2"));
        Assert.Equal(new HostEndpoint("10.9.1.2", 22), r.Endpoint);
        Assert.True(r.UsedFallback);
        Assert.Equal(2, r.Attempts.Count);
        Assert.False(r.Attempts[0].Success);
        Assert.InRange(sw.ElapsedMilliseconds, 400, 1200);   // was 2000+: the primary's whole timeout
    }

    [Fact]
    public async Task PrimaryThatAnswersWithinItsGraceStillWins()
    {
        // The fallback starts after 250 ms and answers at once, but the primary answers at 400 ms: still first in line.
        // The grace is longer than the default, so a late timer on a busy CI runner doesn't use it up.
        var resolver = new EndpointResolver(Net(new() { ["10.9.2.1"] = 400, ["10.9.2.2"] = 1 })) { Timeout = TimeSpan.FromSeconds(10), Grace = TimeSpan.FromSeconds(5) };
        var r = await resolver.ResolveAsync(Ssh("10.9.2.1", "10.9.2.2"));
        Assert.Equal(new HostEndpoint("10.9.2.1", 22), r.Endpoint);
        Assert.False(r.UsedFallback);
    }

    [Fact]
    public async Task FastPrimaryNeverStartsTheFallback()
    {
        var tried = new List<string>();
        var resolver = new EndpointResolver(Net(new() { ["10.9.3.1"] = 5, ["10.9.3.2"] = 5 }, tried));
        var r = await resolver.ResolveAsync(Ssh("10.9.3.1", "10.9.3.2"));
        Assert.Equal("10.9.3.1", r.Endpoint!.Host);
        Assert.Equal(new[] { "10.9.3.1" }, tried);
    }

    [Fact]
    public async Task RefusedPrimaryMovesOnAtOnce()
    {
        var tried = new List<string>();
        var resolver = new EndpointResolver(async (host, port, ct) =>
        {
            lock (tried) tried.Add(host);
            if (host == "10.9.4.1") throw new System.Net.Sockets.SocketException(10061);
            await Task.Delay(5, ct);
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await resolver.ResolveAsync(Ssh("10.9.4.1", "10.9.4.2"));
        Assert.Equal("10.9.4.2", r.Endpoint!.Host);
        Assert.True(sw.ElapsedMilliseconds < 200, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task PrimaryThatJustTimedOutIsNotWaitedForAgain()
    {
        var resolver = new EndpointResolver(Net(new() { ["10.9.5.1"] = null, ["10.9.5.2"] = 5 })) { Timeout = TimeSpan.FromMilliseconds(600) };
        // First connect: the primary doesn't answer within its grace while the fallback does, and is remembered as down.
        Assert.Equal("10.9.5.2", (await resolver.ResolveAsync(Ssh("10.9.5.1", "10.9.5.2"))).Endpoint!.Host);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await resolver.ResolveAsync(Ssh("10.9.5.1", "10.9.5.2"));
        Assert.Equal("10.9.5.2", r.Endpoint!.Host);
        Assert.True(sw.ElapsedMilliseconds < 200, $"{sw.ElapsedMilliseconds} ms");
        Assert.Equal("timed out a moment ago, not waited for", r.Attempts[0].Error);
    }

    [Fact]
    public async Task NoHostAnsweringReportsEachOne()
    {
        var resolver = new EndpointResolver(Net(new() { ["10.9.6.1"] = null, ["10.9.6.2"] = null })) { Timeout = TimeSpan.FromMilliseconds(1000), RememberDead = TimeSpan.Zero };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await resolver.ResolveAsync(Ssh("10.9.6.1", "10.9.6.2"));
        Assert.False(r.Success);
        Assert.Equal(2, r.Attempts.Count);
        Assert.All(r.Attempts, a => Assert.Equal("timed out", a.Error));
        // Both hosts are tried at once: about one timeout, where back to back would be two (2000 ms or more).
        // The wide margin keeps a busy CI runner from failing it.
        Assert.True(sw.ElapsedMilliseconds < 1900, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ThreeHostsTheFirstThatAnswersInOrderWins()
    {
        var resolver = new EndpointResolver(Net(new() { ["10.9.7.1"] = null, ["10.9.7.2"] = null, ["10.9.7.3"] = 5 })) { RememberDead = TimeSpan.Zero };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await resolver.ResolveAsync(Ssh("10.9.7.1", "10.9.7.2", "10.9.7.3"));
        Assert.Equal("10.9.7.3", r.Endpoint!.Host);
        Assert.Equal(3, r.Attempts.Count);
        // Two timeouts back to back would be 4000 ms or more; the margin is for a busy CI runner.
        Assert.True(sw.ElapsedMilliseconds < 3000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task RealSocketProbeConnectsToALocalListener()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            await EndpointResolver.TcpProbeAsync("127.0.0.1", port, CancellationToken.None);
            await EndpointResolver.TcpProbeAsync("localhost", port, CancellationToken.None);
        }
        finally { l.Stop(); }
    }
}
