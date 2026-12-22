using System.Collections.Concurrent;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Data;
using RemoteMan.Gateway;

namespace RemoteMan.App.Services;

/// <summary>
/// This PC's connection to the RemoteMan gateway: the relay client and the local forwarders that sessions and the
/// database connect to. Forwarders listen on 127.0.0.1 only and are reused for the same site and hosts, so a second
/// tab to the same machine or the database's connection pool doesn't open new listeners.
/// </summary>
public enum GatewayState { Off, Connecting, Ok, Down }

public sealed class GatewayService
{
    public static GatewayService Instance { get; } = new();

    private GatewayService()
    {
        // Wi-Fi changed, a cable went in or the VPN came up: check the relay now, and let every connection try
        // the direct path again instead of trusting what was true on the old network.
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            GatewayLog.Write("network changed: trying direct paths again");
            RefreshSoon();
            _paths.Clear();
            foreach (var f in _forwarders.Values) f.ForgetPath();
            foreach (var p in _webProxies.Values) p.ForgetPaths();
        };
    }

    private readonly ConcurrentDictionary<string, LocalForwarder> _forwarders = new();
    private GatewayClient? _client;

    public bool IsConfigured => _client is not null;
    public string? RelayHost => _client?.Relay.Host;
    public string? Device { get; private set; }
    /// <summary>A forwarded connection failed (shown in the status bar).</summary>
    public event Action<string>? Problem;

    public void Configure(GatewayConfig? cfg)
    {
        _watch?.Cancel();
        _watch = null;
        foreach (var f in _forwarders.Values) f.Dispose();
        _forwarders.Clear();
        foreach (var p in _webProxies.Values) p.Dispose();
        _webProxies.Clear();
        _paths.Clear();
        _cfg = null;
        _client?.Dispose();
        _client = null;
        _dbForwarder = null;
        _dbKeys.Clear();
        Device = null;
        if (cfg is null || string.IsNullOrEmpty(cfg.Url) || string.IsNullOrEmpty(cfg.Token)) return;
        try
        {
            _cfg = cfg;
            // Saved protected ("D1…" on Windows, "K1…" on Linux); older settings may hold the token as typed.
            var token = cfg.Token;
            if (LocalSecretProtector.IsProtected(token))
            {
                try { token = new LocalSecretProtector().Unprotect(token); }
                catch (System.Security.Cryptography.CryptographicException) when (!OperatingSystem.IsWindows() && !token.StartsWith("D1", StringComparison.Ordinal)) { }
            }
            _client = new GatewayClient(new Uri(cfg.Url), token);
            // A connector (or the relay link) died under open sessions: they reconnect at once, even with
            // auto-reconnect off, and land on the site's other connector; the database clears its dead pool.
            _client.TunnelsLost += () => { _reroutedAt = DateTime.UtcNow; Rerouted?.Invoke(); };
            Device = cfg.Device;
        }
        catch (Exception) { _client = null; }   // another Windows user's file, or a damaged one: not set up
        State = _client is null ? GatewayState.Off : GatewayState.Connecting;
        Latency = null; Error = null; LiveSites = [];
        Array.Clear(_traffic);
        if (_client is { } c)
        {
            _watch = new CancellationTokenSource();
            _ = WatchAsync(c, _watch.Token);
        }
        Changed?.Invoke();
    }

    // ── The manual switch ──────────────────────────────────────────────────────────────────────────────────────
    private GatewayConfig? _cfg;

    /// <summary>Auto: direct first, the gateway when that fails. Connected: always the gateway. Disconnected: never.</summary>
    public GatewayMode Mode => _cfg?.Mode ?? GatewayMode.Auto;

    /// <summary>The switch was flipped (the settings need saving).</summary>
    public event Action? ModeChanged;

    /// <summary>Connections were closed so they reconnect on the new path (database pools should be cleared).</summary>
    public event Action? Rerouted;

    private DateTime _reroutedAt;

    /// <summary>
    /// Connections were closed on purpose in the last few seconds (the switch was flipped, or a connector went away
    /// and another can take over): sessions that dropped should just reconnect.
    /// </summary>
    public bool JustRerouted => DateTime.UtcNow - _reroutedAt < TimeSpan.FromSeconds(5);

    /// <summary>
    /// A data source name with the local forwarder addresses (127.0.0.1:port) put back to the real servers and
    /// the path last used: "PostgreSQL (10.0.0.5:5432 via school)" rather than "PostgreSQL (127.0.0.1:60518)".
    /// </summary>
    public string Describe(string text)
    {
        if (!text.Contains("127.0.0.1")) return text;
        foreach (var f in _forwarders.Values)
        {
            var shown = f.LastPath ?? f.Targets.FirstOrDefault() ?? "";
            text = text.Replace($"tcp:127.0.0.1,{f.Port}", shown).Replace($"127.0.0.1:{f.Port}", shown);
        }
        // MySQL names the server without its port.
        if (text.Contains("(127.0.0.1)") && _dbForwarder is { } db)
            text = text.Replace("(127.0.0.1)", $"({db.LastPath ?? db.Targets.FirstOrDefault()})");
        return text;
    }

    private LocalForwarder? _dbForwarder;
    private readonly ConcurrentDictionary<string, byte> _dbKeys = new();

    /// <summary>
    /// The data source closed (switched or reconfigured): its database forwarders are closed, so the next one
    /// starts on fresh ones and the status text never names the old server.
    /// </summary>
    public void ReleaseDatabase()
    {
        foreach (var key in _dbKeys.Keys)
            if (_forwarders.TryRemove(key, out var f)) f.Dispose();
        _dbKeys.Clear();
        _dbForwarder = null;
    }

    public void SetMode(GatewayMode mode)
    {
        if (_cfg is null || _cfg.Mode == mode) return;
        _cfg.Mode = mode;
        GatewayLog.Write($"switch set to {mode}");
        _paths.Clear();
        // Open connections on the path that's now switched off are closed, so the database and sessions reconnect
        // on the new one right away instead of staying on the old path until they happen to drop.
        if (mode != GatewayMode.Auto)
        {
            var dropped = 0;
            foreach (var f in _forwarders.Values) dropped += f.Drop(direct: mode == GatewayMode.Connected);
            if (dropped > 0) { _reroutedAt = DateTime.UtcNow; Rerouted?.Invoke(); }
        }
        ModeChanged?.Invoke();
        Changed?.Invoke();
    }

    private bool? Override() => Mode switch { GatewayMode.Connected => true, GatewayMode.Disconnected => false, _ => null };

    // ── Live state for the status pill and box ─────────────────────────────────────────────────────────────────
    private CancellationTokenSource? _watch;
    private readonly double[] _traffic = new double[60];
    private int _trafficAt;
    private long _lastIn, _lastOut;
    private DateTime _nextPing;

    public GatewayState State { get; private set; }
    /// <summary>Round trip to the relay (listing the sites), measured every 15 seconds.</summary>
    public TimeSpan? Latency { get; private set; }
    /// <summary>Why the relay can't be used, when <see cref="State"/> is Down.</summary>
    public string? Error { get; private set; }
    public List<SiteInfo> LiveSites { get; private set; } = [];
    public double InPerSecond { get; private set; }
    public double OutPerSecond { get; private set; }
    /// <summary>Bytes per second, both ways, for the last 60 seconds (oldest first).</summary>
    public double[] Traffic => [.. _traffic[_trafficAt..], .. _traffic[.._trafficAt]];
    /// <summary>The site the box shows: the one last used, else the first online one.</summary>
    public string? ActiveSite =>
        GatewayActivity.LastSite is { } last && LiveSites.Any(s => string.Equals(s.Name, last, StringComparison.OrdinalIgnoreCase)) ? last
        : (LiveSites.FirstOrDefault(s => s.Online) ?? LiveSites.FirstOrDefault())?.Name;
    /// <summary>Raised about once a second while set up, and on every change (from a worker thread).</summary>
    public event Action? Changed;

    /// <summary>
    /// Where this PC is told to use the gateway ("Data source", "3 folders/entries"), for the status box's hint
    /// when nothing has gone through it yet. Set by the main window's view model.
    /// </summary>
    public Func<string?>? UsageSummary { get; set; }

    /// <summary>Measure the relay now (the box was opened).</summary>
    public void RefreshSoon() => _nextPing = DateTime.MinValue;

    private async Task WatchAsync(GatewayClient client, CancellationToken ct)
    {
        _lastIn = GatewayActivity.BytesIn; _lastOut = GatewayActivity.BytesOut;
        _nextPing = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= _nextPing)
            {
                try
                {
                    var (rtt, sites) = await client.PingAsync(ct);
                    if (ct.IsCancellationRequested) return;
                    Latency = rtt; LiveSites = sites; Error = null; State = GatewayState.Ok;
                    _nextPing = DateTime.UtcNow.AddSeconds(15);
                }
                catch (Exception) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    Latency = null; State = GatewayState.Down;
                    Error = ex is RelayRefusedException or GatewayException ? ex.Message : $"Can't reach {client.Relay.Host}: {ex.GetBaseException().Message}";
                    _nextPing = DateTime.UtcNow.AddSeconds(3);
                }
            }
            long i = GatewayActivity.BytesIn, o = GatewayActivity.BytesOut;
            InPerSecond = i - _lastIn; OutPerSecond = o - _lastOut;
            _lastIn = i; _lastOut = o;
            _traffic[_trafficAt] = InPerSecond + OutPerSecond;
            _trafficAt = (_trafficAt + 1) % _traffic.Length;
            Changed?.Invoke();
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Saves an invite into the settings (token under DPAPI) and starts using it.</summary>
    public static GatewayConfig FromInvite(GatewayInvite invite) =>
        new() { Url = invite.Url, Token = new LocalSecretProtector().Protect(invite.Token), Device = invite.Device };

    public GatewayClient Client => _client ?? throw new GatewayException("The gateway isn't set up on this PC. Paste your invite under More > Integrations > Gateway settings.");

    /// <summary>The site names this device may use (empty when not set up or the relay can't be reached).</summary>
    public async Task<List<SiteInfo>> SitesAsync(bool refresh = false)
    {
        if (_client is null) return [];
        try { return await _client.GetSitesAsync(refresh); }
        catch (Exception) { return []; }
    }

    private readonly ConcurrentDictionary<string, GatewayWebProxy> _webProxies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The site's web proxy for browser tabs (one per site, kept while the gateway is set up): each host a page asks
    /// for goes directly when it answers, else through the site; it follows the switch and the off-site memory.
    /// </summary>
    public GatewayWebProxy? WebProxy(string site)
    {
        if (_client is not { } client) return null;
        return _webProxies.GetOrAdd(site, s =>
        {
            var p = new GatewayWebProxy(client, s) { Override = Override, PreferGateway = () => PreferGateway(s) };
            // Only the gateway counts as a sign of being off-site: a page reaching a public host directly says nothing.
            p.Used += direct => { if (!direct) RecordPath(s, false); };
            p.Failed += m => Problem?.Invoke(m);
            return p;
        });
    }

    public LocalForwarder Forwarder(string site, IReadOnlyList<string> targets, bool directFirst) =>
        _forwarders.GetOrAdd(ForwarderKey(site, targets, directFirst), key =>
        {
            var f = new LocalForwarder(Client, site, targets, directFirst);
            f.Failed += m => Problem?.Invoke(m);
            f.Trace += m => GatewayLog.Write($"{site}: {m}");
            f.Used += direct => RecordPath(site, direct);
            // Back on site: the database's connections still on the gateway are closed so it reconnects directly
            // and the gateway goes idle. Sessions keep their tunnel until they close; their next connect is direct.
            f.BackOnSite += () =>
            {
                RecordPath(site, true);
                if (_dbKeys.ContainsKey(key) && f.Drop(direct: false) > 0) { _reroutedAt = DateTime.UtcNow; Rerouted?.Invoke(); }
                Changed?.Invoke();
            };
            f.Override = Override;
            return f;
        });

    private static string ForwarderKey(string site, IReadOnlyList<string> targets, bool directFirst) =>
        $"{site}|{string.Join(",", targets)}|{directFirst}";

    private readonly ConcurrentDictionary<string, (DateTime At, bool Direct)> _paths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A connection to something at <paramref name="site"/> just went directly (true) or through the gateway.</summary>
    public void RecordPath(string site, bool direct) => _paths[site] = (DateTime.UtcNow, direct);

    /// <summary>
    /// True when the last connection to <paramref name="site"/> (forwarders try the direct path every 15 seconds
    /// while on the gateway, so it keeps this fresh) needed the gateway in the last 10 minutes: this PC is off-site, so entries
    /// skip the direct try and its timeout. Back on site, the next direct success flips it.
    /// </summary>
    public bool PreferGateway(string site) => Mode == GatewayMode.Connected ||
        _paths.TryGetValue(site, out var p) && !p.Direct && DateTime.UtcNow - p.At < TimeSpan.FromMinutes(10);

    /// <summary>
    /// For a data source that names a gateway site: each database server becomes a local forwarder that tries the
    /// server directly first (unless "always") and otherwise goes through the site. Null = connect directly.
    /// </summary>
    public DataSourceFactory.Route? RouteFor(DataSourceConfig cfg, string? site = null)
    {
        site ??= cfg.GatewaySite;
        // Switched off: the database connects on its own, exactly as without a gateway (no local forwarder between).
        if (site is not { Length: > 0 } || cfg.Kind == DataSourceKind.Sqlite || _client is null || Mode == GatewayMode.Disconnected) return null;
        var always = cfg.GatewaySite is { Length: > 0 } && cfg.GatewayAlways;
        return (host, port) =>
        {
            string[] targets = [GatewayProtocol.FormatTarget(host, port)];
            var f = Forwarder(site, targets, !always);
            _dbKeys[ForwarderKey(site, targets, !always)] = 0;
            _dbForwarder ??= f;
            return ("127.0.0.1", f.Port);
        };
    }

    /// <summary>
    /// The site everything uses when nothing names one: the data source's own, else the relay's only site for this
    /// PC. With one site there's nothing to choose, so a gateway set up on this PC just works: every connection
    /// tries directly first and falls back to the site, and once off-site is noticed the direct try is skipped.
    /// </summary>
    public string? DefaultSite(DataSourceConfig cfg)
    {
        if (_client is null) return null;
        if (cfg.GatewaySite is { } own) return own.Length > 0 ? own : null;
        return LiveSites.Count == 1 ? LiveSites[0].Name : _startupSite;
    }

    private string? _startupSite;

    /// <summary>The data source in use (set at startup), whose site the integrations use too.</summary>
    public DataSourceConfig? ActiveSource { get; set; }

    /// <summary>
    /// For Zabbix, Oxidized and other web APIs that have no jump host of their own: where to open the TCP
    /// connection instead of host:port, a local forwarder that tries directly first and goes through the site
    /// when that fails (and follows the Connected/Disconnected switch). Null = no gateway, connect directly.
    /// </summary>
    public Func<System.Net.EndPoint>? ViaFor(string host, int port)
    {
        if (ActiveSource is not { } cfg || DefaultSite(cfg) is not { } site) return null;
        var f = Forwarder(site, [GatewayProtocol.FormatTarget(host, port)], directFirst: true);
        return () => new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, f.Port);
    }

    /// <summary>Asks the relay for the sites once at startup (a few seconds at most), so the database can use the only one.</summary>
    public async Task<string?> DefaultSiteAtStartupAsync(DataSourceConfig cfg)
    {
        if (_client is null) return null;
        if (cfg.GatewaySite is { } own) return own.Length > 0 ? own : null;
        try
        {
            var sites = await SitesAsync().WaitAsync(TimeSpan.FromSeconds(4));
            return _startupSite = sites.Count == 1 ? sites[0].Name : null;
        }
        catch (TimeoutException) { return null; }
    }

    /// <summary>host:port for each of an entry's hosts, in fallback order, with the kind's default port filled in.</summary>
    public static List<string> Targets(Entry e, IEnumerable<HostEndpoint> endpoints, string? url = null)
    {
        var fallback = Entry.DefaultPort(e.Kind);
        if (e.Kind == EntryKind.Web && Uri.TryCreate(url, UriKind.Absolute, out var u)) fallback = u.Port > 0 ? u.Port : u.Scheme == "http" ? 80 : 443;
        return endpoints.Where(x => !string.IsNullOrWhiteSpace(x.Host))
            .Select(x => GatewayProtocol.FormatTarget(x.Host.Trim(), x.Port > 0 ? x.Port : fallback)).Distinct().ToList();
    }
}

/// <summary>
/// %LOCALAPPDATA%\RemoteMan\gateway.log: each forwarded connection's path and outcome, so "why won't the database
/// connect" can be read instead of guessed. Kept under 1 MB (the previous file is gateway.log.1).
/// </summary>
internal static class GatewayLog
{
    private static readonly object Gate = new();
    public static string File => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "RemoteMan", "gateway.log");

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                var f = new System.IO.FileInfo(File);
                f.Directory?.Create();
                if (f.Exists && f.Length > 1_000_000) System.IO.File.Move(f.FullName, f.FullName + ".1", overwrite: true);
                System.IO.File.AppendAllText(f.FullName, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
