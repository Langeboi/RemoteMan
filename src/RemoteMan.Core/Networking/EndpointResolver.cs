using System.Diagnostics;
using System.Net.Sockets;
using RemoteMan.Core.Model;

namespace RemoteMan.Core.Networking;

public sealed record EndpointAttempt(HostEndpoint Endpoint, bool Success, TimeSpan Elapsed, string? Error);

public sealed record ResolveResult(HostEndpoint? Endpoint, IReadOnlyList<EndpointAttempt> Attempts)
{
    public bool Success => Endpoint is not null;
    public bool UsedFallback => Success && Attempts.Count > 1;
}

/// <summary>
/// Picks the first reachable endpoint: primary first, then each fallback in order.
/// A TCP connect is a cheap, protocol-neutral reachability test that runs before the
/// (much slower) RDP/SSH handshake.
/// <para>
/// The hosts are probed with a head start each instead of one after the other ("happy eyeballs"): the primary
/// starts at once, and each fallback starts when the one before it fails or after <see cref="Stagger"/>,
/// whichever comes first. The order still decides: an earlier host that answers within <see cref="Grace"/> of
/// starting always beats a later one. So a primary that answers is used as before, while a silent primary
/// costs about <see cref="Grace"/> instead of the full <see cref="Timeout"/>.
/// A host that timed out in the last <see cref="RememberDead"/> loses that head start for the next connect,
/// so opening several sessions while a primary is down doesn't wait on it each time.
/// </para>
/// </summary>
public sealed class EndpointResolver
{
    private readonly Func<string, int, CancellationToken, Task> _probe;

    /// <summary>Hosts that timed out recently (host:port, lower case) and when, shared by every resolver.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> Dead = new();

    public EndpointResolver(Func<string, int, CancellationToken, Task>? probe = null)
    {
        _probe = probe ?? TcpProbeAsync;
    }

    /// <summary>How long one host gets to answer.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>How long a host runs alone before the next one is started alongside it.</summary>
    public TimeSpan Stagger { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>How long an earlier host keeps its priority over a later one that already answered.</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>How long a host that timed out loses its priority. Zero turns that off.</summary>
    public TimeSpan RememberDead { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>The clock, for tests.</summary>
    public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>Forgets which hosts timed out recently (tests, or after the network changed).</summary>
    public static void ForgetDeadHosts() => Dead.Clear();

    private static string Key(HostEndpoint ep) => $"{ep.Host.ToLowerInvariant()}:{ep.Port}";

    private sealed class Probe(int order, HostEndpoint target)
    {
        public readonly int Order = order;
        public readonly HostEndpoint Target = target;
        public Task? Running;
        public Stopwatch? Clock;
        public bool Done;
        public bool Success;
        public TimeSpan Elapsed;
        public string? Error;
        public bool RecentlyDead;
    }

    public async Task<ResolveResult> ResolveAsync(Entry entry, CancellationToken ct = default)
    {
        var defaultPort = Entry.DefaultPort(entry.Kind);
        // Everything in the entry's order; junk ("is not a valid host") is skipped, not fatal.
        var rows = new List<(HostEndpoint Raw, Probe? Probe)>();
        var probes = new List<Probe>();
        foreach (var raw in entry.Endpoints.Where(e => !string.IsNullOrWhiteSpace(e.Host)))
        {
            // "10.0.0.5:8443" or "https://10.0.0.5" typed into the host box still works.
            if (Clean(raw) is not { } ep) { rows.Add((raw, null)); continue; }
            var target = ep.Port > 0 ? ep : ep with { Port = defaultPort };
            var p = new Probe(probes.Count, target);
            p.RecentlyDead = RememberDead > TimeSpan.Zero && Dead.TryGetValue(Key(target), out var at) && Now() - at < RememberDead;
            probes.Add(p);
            rows.Add((raw, p));
        }
        if (probes.Count == 0) return Result(rows, null);

        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = Stopwatch.StartNew();
        var signal = new SemaphoreSlim(0);

        void Start(Probe p)
        {
            p.Clock = Stopwatch.StartNew();
            p.Running = RunAsync(p);
        }

        async Task RunAsync(Probe p)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(all.Token);
            cts.CancelAfter(Timeout);
            try
            {
                await _probe(p.Target.Host, p.Target.Port, cts.Token);
                p.Success = true;
                Dead.TryRemove(Key(p.Target), out _);
            }
            catch (OperationCanceledException) when (!all.IsCancellationRequested)
            {
                p.Error = "timed out";
                if (RememberDead > TimeSpan.Zero) Dead[Key(p.Target)] = Now();
            }
            catch (OperationCanceledException) { p.Error = "cancelled"; }
            catch (Exception ex) { p.Error = ex.Message; }   // refused, no route, name not found…
            p.Elapsed = p.Clock!.Elapsed;
            p.Done = true;
            signal.Release();
        }

        // Hosts that timed out a moment ago are started together with the next one and have no priority.
        var next = 0;
        void StartNext()
        {
            while (next < probes.Count)
            {
                var p = probes[next++];
                Start(p);
                if (!p.RecentlyDead) break;
            }
        }
        StartNext();

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // The winner: the first host in order that answered, once every host before it has failed, lost its
                // priority, or had its grace time. A host that hasn't started yet can't win over one that answered.
                Probe? winner = null;
                var waitFor = TimeSpan.MaxValue;
                foreach (var p in probes)
                {
                    if (p.Running is null) break;
                    if (p.Done && p.Success) { winner = p; break; }
                    if (p.Done) continue;
                    // Still running: it blocks the later hosts only while it has priority.
                    if (p.RecentlyDead) continue;
                    var left = Grace - p.Clock!.Elapsed;
                    if (left <= TimeSpan.Zero) continue;
                    // A later host that already answered waits for this one, but no longer than its grace.
                    if (probes.Skip(p.Order + 1).Any(q => q.Done && q.Success)) { waitFor = left; break; }
                    break;
                }
                if (winner is not null)
                {
                    // Every earlier host is done or out of grace (checked above). One still running didn't answer in
                    // its grace while this one did: remembered as down, so the next connect doesn't wait on it either.
                    if (RememberDead > TimeSpan.Zero)
                        foreach (var p in probes.Take(winner.Order).Where(p => !p.Done && !p.RecentlyDead))
                            Dead[Key(p.Target)] = Now();
                    all.Cancel();
                    return Result(rows, winner);
                }
                if (probes.All(p => p.Running is not null && p.Done)) return Result(rows, null);

                // Wake on the next finish, the next stagger start, or the end of the grace a later winner waits on.
                var wake = waitFor;
                var anyRunning = probes.Any(p => p.Running is not null && !p.Done);
                if (next < probes.Count)
                {
                    // Start the next host now if nothing is running (all before it failed), else after the stagger.
                    var last = probes[next - 1];
                    var untilNext = anyRunning ? Stagger - last.Clock!.Elapsed : TimeSpan.Zero;
                    if (untilNext <= TimeSpan.Zero) { StartNext(); continue; }
                    if (untilNext < wake) wake = untilNext;
                }
                if (wake == TimeSpan.MaxValue) await signal.WaitAsync(ct);
                else await signal.WaitAsync(wake + TimeSpan.FromMilliseconds(1), ct);
            }
        }
        finally
        {
            all.Cancel();
        }
    }

    /// <summary>Attempts in the entry's order, up to and including the winner (as the sequential resolver reported them).</summary>
    private static ResolveResult Result(List<(HostEndpoint Raw, Probe? Probe)> rows, Probe? winner)
    {
        var attempts = new List<EndpointAttempt>();
        foreach (var (raw, p) in rows)
        {
            if (p is null) { attempts.Add(new(raw, false, TimeSpan.Zero, "is not a valid host name or IP address")); continue; }
            if (ReferenceEquals(p, winner)) { attempts.Add(new(p.Target, true, p.Elapsed, null)); break; }
            if (p.Running is null) continue;   // never started: a host before it answered
            attempts.Add(new(p.Target, false, p.Done ? p.Elapsed : p.Clock!.Elapsed, p.Done ? p.Error : p.RecentlyDead ? "timed out a moment ago, not waited for" : "slower than a fallback"));
        }
        return new ResolveResult(winner?.Target, attempts);
    }

    /// <summary>
    /// A TCP connect to the host. A name with several addresses (IPv6 and IPv4, or round robin) tries them with a
    /// short head start each instead of one after the other, so an address that doesn't route (a common AAAA
    /// record in a lab without IPv6) doesn't eat the whole timeout.
    /// </summary>
    public static async Task TcpProbeAsync(string host, int port, CancellationToken ct)
    {
        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            using var c = new TcpClient(ip.AddressFamily);
            await c.ConnectAsync(ip, port, ct);
            return;
        }
        var addresses = await System.Net.Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        if (addresses.Length == 1)
        {
            using var c = new TcpClient(addresses[0].AddressFamily);
            await c.ConnectAsync(addresses[0], port, ct);
            return;
        }
        await RaceAsync(addresses, port, TimeSpan.FromMilliseconds(150), ct);
    }

    private static async Task RaceAsync(System.Net.IPAddress[] addresses, int port, TimeSpan stagger, CancellationToken ct)
    {
        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task>();
        Exception? last = null;
        async Task One(System.Net.IPAddress a)
        {
            using var c = new TcpClient(a.AddressFamily);
            await c.ConnectAsync(a, port, all.Token);
        }
        try
        {
            for (var i = 0; i < addresses.Length || running.Count > 0;)
            {
                if (i < addresses.Length) running.Add(One(addresses[i++]));
                var delay = i < addresses.Length ? Task.Delay(stagger, all.Token) : null;
                var done = delay is null ? await Task.WhenAny(running) : await Task.WhenAny(running.Append(delay));
                if (done == delay) continue;
                running.Remove(done);
                if (done.IsCompletedSuccessfully) return;
                ct.ThrowIfCancellationRequested();
                last = done.Exception?.GetBaseException() ?? last;
            }
        }
        finally
        {
            all.Cancel();
            foreach (var t in running) _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    /// <summary>Parses "host", "host:port", "[v6]:port" and "scheme://host:port/path".</summary>
    public static HostEndpoint Parse(string text)
    {
        text = text.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) && text.Contains("://"))
            return new HostEndpoint(uri.Host.Trim('[', ']'), uri.IsDefaultPort ? 0 : uri.Port);
        if (text.StartsWith('[') && text.IndexOf(']') is var close and > 0)
        {
            var host = text[1..close];
            var rest = text[(close + 1)..];
            return new HostEndpoint(host, rest.StartsWith(':') && int.TryParse(rest[1..], out var p6) ? p6 : 0);
        }
        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon && int.TryParse(text[(colon + 1)..], out var port))
            return new HostEndpoint(text[..colon], port);
        return new HostEndpoint(text);
    }

    /// <summary>
    /// The endpoint as something a socket or URL can use: trimmed, with a scheme, path or ":port" typed into
    /// the host box moved out of it, and IPv6 brackets removed. Null when what is left is not a host name or
    /// IP address, or the port is out of range. Never throws.
    /// </summary>
    public static HostEndpoint? Clean(HostEndpoint? ep)
    {
        var text = (ep?.Host ?? "").Trim();
        if (text.Length == 0) return null;
        var port = ep!.Port;
        try
        {
            if (!text.Contains("://", StringComparison.Ordinal) && text.IndexOfAny(['/', '\\', '?', '#']) is var cut and > 0)
                text = text[..cut];
            var parsed = Parse(text);
            text = parsed.Host.Trim().Trim('[', ']');
            if (parsed.Port > 0) port = parsed.Port;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or UriFormatException) { return null; }
        if (port is < 0 or > 65535) return null;
        if (text.Length == 0 || Uri.CheckHostName(text) == UriHostNameType.Unknown) return null;
        return new HostEndpoint(text, port);
    }
}
