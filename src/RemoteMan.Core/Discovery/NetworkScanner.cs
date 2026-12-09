using System.Collections.Concurrent;
using System.Net.Sockets;
using RemoteMan.Core.Model;

namespace RemoteMan.Core.Discovery;

/// <summary>One range to scan, and the gateway site to reach it through (null = directly).</summary>
public sealed record ScanTarget(string Range, string? Site, string? Label = null);

public sealed class ScanJob
{
    public required IReadOnlyList<ScanTarget> Targets { get; init; }
    public required IReadOnlyList<ScanService> Services { get; init; }
    /// <summary>Logins to try on SSH, RDP (NLA) and web pages with a login pop-up, in this order.</summary>
    public IReadOnlyList<ScanCredential> Credentials { get; init; } = [];
}

public sealed record ScanProgress(int Done, int Total, int Found, string? Current);

/// <summary>
/// Finds devices: every address of every range gets a TCP connect on each chosen port; open ports are then
/// identified by talking the protocol (an SSH banner, an RDP negotiation, an HTTP reply), named (logins, DNS,
/// NetBIOS, certificates) and, when logins are given, checked with them. Works directly and through the gateway:
/// <see cref="DialerFor"/> decides how a connection is made.
/// </summary>
public sealed class NetworkScanner
{
    /// <summary>Connections for a site (null = from this PC).</summary>
    public required Func<string?, Dialer> DialerFor { get; init; }
    public ISshLoginChecker? Ssh { get; init; }
    /// <summary>This PC's ARP table, for MAC addresses on the local network (Windows). Null = none.</summary>
    public Func<string, string?>? MacLookup { get; init; }

    /// <summary>How long a port gets to accept, directly. Through the gateway the connector's own timeout applies.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(900);
    public TimeSpan GatewayConnectTimeout { get; init; } = TimeSpan.FromSeconds(6);
    /// <summary>Connection attempts at once, directly and through the gateway.</summary>
    public int Parallel { get; init; } = 192;
    public int GatewayParallel { get; init; } = 24;
    /// <summary>A host with this many open ports and not one of them answering like its protocol is a firewall
    /// that accepts everything, not a device.</summary>
    public int TarpitPorts { get; init; } = 4;

    public static Dialer DirectDialer(TimeSpan timeout) => async (host, port, ct) =>
    {
        var tcp = new TcpClient { NoDelay = true };
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        try
        {
            await tcp.ConnectAsync(host, port, t.Token);
            return new OwnedStream(tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    };

    public async Task RunAsync(ScanJob job, Action<ScanHost> found, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var plan = job.Targets
            .SelectMany(t => ScanRange.Parse(t.Range).Hosts.Select(h => (Host: h, Target: t)))
            .GroupBy(x => (x.Host.ToLowerInvariant(), x.Target.Site?.ToLowerInvariant()))
            .Select(g => g.First())
            .ToList();
        var total = plan.Count;
        var done = 0;
        var hits = 0;
        progress?.Report(new ScanProgress(0, total, 0, null));

        var direct = new SemaphoreSlim(Parallel);
        var viaGateway = new SemaphoreSlim(GatewayParallel);
        // Hosts in flight: enough that every connection slot is busy, without starting thousands of tasks.
        var perHost = Math.Max(1, job.Services.Count);
        var hostParallel = Math.Max(4, Parallel / perHost);

        await System.Threading.Tasks.Parallel.ForEachAsync(plan, new ParallelOptions { MaxDegreeOfParallelism = hostParallel, CancellationToken = ct }, async (item, token) =>
        {
            var site = item.Target.Site is { Length: > 0 } s ? s : null;
            var gate = site is null ? direct : viaGateway;
            var dialer = site is null ? DirectDialer(ConnectTimeout) : Limited(DialerFor(site), GatewayConnectTimeout);
            ScanHost? host = null;
            try { host = await ScanHostAsync(item.Host, item.Target, site, dialer, gate, job, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { /* one odd host never stops the scan */ }
            if (host is not null) { Interlocked.Increment(ref hits); found(host); }
            var n = Interlocked.Increment(ref done);
            progress?.Report(new ScanProgress(n, total, Volatile.Read(ref hits), item.Host));
        });
    }

    private static Dialer Limited(Dialer inner, TimeSpan timeout) => async (host, port, ct) =>
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        return await inner(host, port, t.Token);
    };

    private async Task<ScanHost?> ScanHostAsync(string address, ScanTarget target, string? site, Dialer dial, SemaphoreSlim gate,
        ScanJob job, CancellationToken ct)
    {
        // 1. Which ports accept a connection.
        var open = new ConcurrentBag<ScanService>();
        await Task.WhenAll(job.Services.Select(async svc =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var s = await dial(address, svc.Port, ct);
                open.Add(svc);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            finally { gate.Release(); }
        }));
        if (open.IsEmpty) return null;

        var host = new ScanHost { Address = address, Range = target.Label ?? target.Range, Site = site };
        if (!System.Net.IPAddress.TryParse(address, out _)) host.AddName(address, NameSource.Typed);

        // 2. What each open port is, and (from this PC only) the names DNS and NetBIOS know.
        var pairs = new ConcurrentBag<(ServiceFinding Finding, ProbeExtras Extras)>();
        var identify = Task.WhenAll(open.Select(async svc =>
        {
            var (finding, x) = await ServiceProbes.IdentifyAsync(dial, address, svc, ct);
            lock (host.Services) host.Services.Add(finding);
            pairs.Add((finding, x));
        }));
        var names = site is null ? LookUpNamesAsync(host, ct) : Task.CompletedTask;
        await Task.WhenAll(identify, names);
        host.Services.Sort((a, b) => Order(a).CompareTo(Order(b)));

        if (!host.Services.Any(f => f.Confirmed) && host.Services.Count >= TarpitPorts) return null;
        // An HTTP port that only sends you to HTTPS, when HTTPS was found too: the HTTPS entry is the one you want.
        if (host.Services.Any(f => f.Kind == EntryKind.Web && f.Tls && f.Confirmed))
            foreach (var (f, x) in pairs.Where(p => p.Extras.RedirectsToHttps)) f.RedirectsToHttps = true;

        ApplyFingerprints(host, pairs.ToList());

        // 3. Logins: the device itself says yes or no, and a working SSH login also tells its name.
        if (job.Credentials.Count > 0) await TryLoginsAsync(host, dial, site, job.Credentials, ct);
        return host;
    }

    private static int Order(ServiceFinding f) => f.Kind switch
    {
        EntryKind.Rdp => 0, EntryKind.Ssh => 1, EntryKind.Web => f.Tls ? 2 : 3, _ => 4,
    } * 100000 + f.Port;

    private async Task LookUpNamesAsync(ScanHost host, CancellationToken ct)
    {
        var dns = NameLookups.ReverseDnsAsync(host.Address, TimeSpan.FromSeconds(2), ct);
        var nb = NameLookups.NetBiosAsync(host.Address, TimeSpan.FromMilliseconds(1200), ct);
        var (name, confirmed) = await dns;
        host.AddName(name, confirmed ? NameSource.DnsConfirmed : NameSource.Dns);
        var (nbName, nbMac) = await nb;
        host.AddName(nbName, NameSource.NetBios);
        host.Mac = MacLookup?.Invoke(host.Address) ?? nbMac;
    }

    private static void ApplyFingerprints(ScanHost host, List<(ServiceFinding Finding, ProbeExtras Extras)> pairs)
    {
        var extras = pairs.Select(p => p.Extras).ToList();
        foreach (var x in extras)
        {
            host.AddName(x.RdpCertificateName, NameSource.RdpCertificate);
            host.AddName(x.CertificateName, NameSource.WebCertificate);
        }
        foreach (var f in host.Services.Where(f => f.Title is not null))
            host.AddName(Fingerprint.NameFromTitle(f.Title), NameSource.WebCertificate);

        // A product's web page names it best (Proxmox runs on Debian, but it's a Proxmox host).
        foreach (var (f, x) in pairs.Where(p => p.Finding.Kind == EntryKind.Web && p.Finding.Confirmed))
        {
            var g = Fingerprint.FromWeb(f.Title, x.Server, x.CertificateText);
            if (g.Os is not null) { host.Vendor ??= g.Vendor; host.Os ??= g.Os; break; }
        }
        if (host.Os is null && extras.FirstOrDefault(x => x.SshBanner is not null)?.SshBanner is { } banner)
        {
            var g = Fingerprint.FromSshBanner(banner);
            host.Vendor ??= g.Vendor;
            host.Os ??= g.Os;
        }
        if (host.Os is null && host.Services.Any(f => f.Confirmed && f.Kind is EntryKind.Rdp or EntryKind.PowerShell))
        {
            host.Vendor ??= "windows";
            host.Os = "Windows";
        }
    }

    private async Task TryLoginsAsync(ScanHost host, Dialer dial, string? site, IReadOnlyList<ScanCredential> creds, CancellationToken ct)
    {
        // A login that worked on one service of this host is tried first on the others.
        Guid? worked = null;
        IEnumerable<ScanCredential> Ordered() => worked is { } w ? creds.OrderBy(c => c.Id == w ? 0 : 1) : creds;

        foreach (var f in host.Services.Where(f => f.Confirmed).ToList())
        {
            Func<ScanCredential, Task<LoginAttempt>>? check = f.Kind switch
            {
                EntryKind.Ssh when Ssh is not null => c => SshAsync(c),
                EntryKind.Rdp when f.Nla => c => LoginChecks.RdpAsync(dial, host.Address, f.Port, c, ct),
                EntryKind.Web when f.BasicAuth => c => LoginChecks.HttpBasicAsync(dial, host.Address, f.Port, f.Tls, c, ct),
                _ => null,
            };
            if (check is null) continue;

            async Task<LoginAttempt> SshAsync(ScanCredential c)
            {
                if (site is null) return await Ssh!.CheckAsync(host.Address, f.Port, c, host.Vendor, ct);
                await using var bridge = new LoopbackBridge(dial, host.Address, f.Port);
                return await Ssh!.CheckAsync("127.0.0.1", bridge.Port, c, host.Vendor, ct);
            }

            var notes = new List<string>();
            foreach (var c in Ordered())
            {
                if (f.Kind != EntryKind.Ssh && !c.HasPassword) continue;
                if (f.Kind == EntryKind.Ssh && !c.HasPassword && !c.HasKey) continue;
                LoginAttempt a;
                try { a = await check(c); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { a = new LoginAttempt(LoginOutcome.Failed, Note: ex.GetBaseException().Message); }
                if (a.Outcome == LoginOutcome.Accepted)
                {
                    f.CredentialId = c.Id;
                    worked = c.Id;
                    notes.Add($"{c.Name}: logged in");
                    host.AddName(a.HostName, NameSource.Login);
                    if (a.Os is { Length: > 0 } os) host.Os = os;
                    break;
                }
                if (a.Outcome == LoginOutcome.NotTried) { if (a.Note is not null) notes.Add(a.Note); break; }
                notes.Add($"{c.Name}: {(a.Outcome == LoginOutcome.Rejected ? "refused" : "couldn't check")}{(a.Note is { } n ? $" ({n})" : "")}");
            }
            f.LoginNote = notes.Count > 0 ? string.Join("; ", notes) : f.LoginNote;
        }
    }

    /// <summary>A NetworkStream that also closes its TcpClient.</summary>
    private sealed class OwnedStream(TcpClient tcp) : Stream
    {
        private readonly NetworkStream _s = tcp.GetStream();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _s.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _s.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _s.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _s.ReadAsync(buffer, offset, count, ct);
        public override void Write(byte[] buffer, int offset, int count) => _s.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _s.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _s.WriteAsync(buffer, offset, count, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _s.Dispose(); tcp.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
