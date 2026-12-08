using System.Data.Common;
using Npgsql;
using RemoteMan.Core.Storage;

namespace RemoteMan.Data;

/// <summary>
/// Recommended shared backend. Writes call pg_notify inside the transaction, which
/// PostgreSQL delivers to every listening client the instant the transaction commits,
/// so other users see changes in milliseconds with no polling load on the server.
/// </summary>
public sealed class PostgresDataSource : SqlDataSource
{
    private const string Channel = "remoteman";
    private CancellationTokenSource? _listenCts;
    private Task? _listenTask;

    public PostgresDataSource(string connectionString, int pollMs = 5000) : base(connectionString, pollMs)
    {
        _effective = connectionString;
        _configured = connectionString;
    }

    private readonly string _configured;

    /// <summary>
    /// The configured addresses are local gateway forwarders (set by DataSourceFactory when it routes the source): the
    /// real addresses the servers report about each other may not be reachable from here, and a connection takes longer.
    /// </summary>
    public bool ViaGateway { get; set; }

    public override string DisplayName => $"PostgreSQL ({new NpgsqlConnectionStringBuilder(_effective).Host})";
    public override DataSourceKind Kind => DataSourceKind.PostgreSql;

    protected override void ClearPool() { try { NpgsqlConnection.ClearPool((NpgsqlConnection)CreateConnection()); } catch { } }
    protected override DbConnection CreateConnection() => new NpgsqlConnection(_connectionString ??= WithAppName(_effective));

    private string? _connectionString;

    // The connection string in use: the configured one with the current primary first, plus the other server of a
    // remoteman-db pair when only one was configured (see FollowPrimaryAsync).
    private volatile string _effective;

    /// <summary>The server we are on is a standby (a read-only replica), and no primary could be reached.</summary>
    public bool OnStandby { get; private set; }

    /// <summary>
    /// Why the source is on the standby, for the status bar: the primary doesn't answer (it is down, or a failover is
    /// under way), or the source only knows the standby.
    /// </summary>
    public string StandbyNote => HostEntries(new NpgsqlConnectionStringBuilder(_effective)).Count > 1
        ? "primary not answering: read-only on the standby until it is back or the standby takes over"
        : "standby copy, read-only: add the primary server to the data source to make changes";

    protected override string ReadOnlyMessage => OnStandby
        ? HostEntries(new NpgsqlConnectionStringBuilder(_effective)).Count > 1
            ? "The primary database server doesn't answer right now, so RemoteMan is on the standby copy, which can only be read. " +
              "Saving works again as soon as the primary is back or the standby has taken over (with automatic failover, within a minute)."
            : $"{new NpgsqlConnectionStringBuilder(_effective).Host} is the standby copy of the database, which can only be read. " +
              "Add the primary server to the data source (Host=primary,standby) to make changes."
        : base.ReadOnlyMessage;

    public override async Task InitializeAsync(CancellationToken ct = default)
    {
        await FollowPrimaryAsync(ct, force: true);
        await base.InitializeAsync(ct);
    }

    protected override async Task<bool> TryBecomeWritableAsync(CancellationToken ct)
    {
        if (!OnStandby && !ReadOnlyBecauseOfServer) return false;
        ClearPool();
        return await FollowPrimaryAsync(ct, force: true);
    }

    protected override async Task RecoverAsync(CancellationToken ct)
    {
        ClearPool();
        await FollowPrimaryAsync(ct);
    }

    private readonly SemaphoreSlim _followGate = new(1, 1);
    private long _lastFollow;

    /// <summary>
    /// Points the connection at the server that takes writes right now, and says whether there is one.
    /// <para>
    /// Every server the source knows is asked at once (a dead one costs its connect timeout in parallel, not in
    /// front of the others), and the primary moves to the front of the host list. Npgsql tries hosts in order, so
    /// from then on every new connection goes straight to the primary instead of first waiting out a server that
    /// is down. That is what makes a failover quick for RemoteMan: as soon as the standby has taken over, the next
    /// attempt finds it, without waiting for Npgsql's cached "that one is a standby" to expire.
    /// </para>
    /// <para>
    /// A remoteman-db server also names the other server of its pair (remoteman_admin.pair_status()): a standby its
    /// primary, a primary its standby. A source given only one address adds the other, so it still finds the
    /// database after that one server dies. If two servers ever answer as primary, the newer timeline wins: that is
    /// the one that took over, and the other is about to step down.
    /// </para>
    /// <para>
    /// When no primary answers but a standby does, the source works read-only on the standby (rather than offline)
    /// and looks for a primary again every few seconds. When nothing answers, the connection is left as it is.
    /// </para>
    /// </summary>
    public async Task<bool> FollowPrimaryAsync(CancellationToken ct, bool force = false)
    {
        // One check at a time; callers that pile up during an outage share the result of the one running.
        if (!await _followGate.WaitAsync(0, ct))
        {
            await _followGate.WaitAsync(ct);
            _followGate.Release();
            return !OnStandby;
        }
        try
        {
            var now = Environment.TickCount64;
            if (!force && now - Interlocked.Read(ref _lastFollow) < 1000) return !OnStandby;
            await FollowCoreAsync(ct);
            Interlocked.Exchange(ref _lastFollow, Environment.TickCount64);
            return !OnStandby;
        }
        finally { _followGate.Release(); }
    }

    /// <summary>What one server said about itself.</summary>
    public sealed record ServerState(string Entry, bool InRecovery, int Timeline, string? PeerHost, int PeerPort);

    private async Task FollowCoreAsync(CancellationToken ct)
    {
        NpgsqlConnectionStringBuilder b;
        try { b = new NpgsqlConnectionStringBuilder(_effective); } catch (ArgumentException) { return; }
        var hosts = HostEntries(b);
        if (hosts.Count == 0 || hosts.Any(h => h.StartsWith('/'))) return;   // Unix sockets: nothing to choose
        // Direct: a server on the LAN answers in milliseconds, so a few seconds is plenty. Through a gateway
        // forwarder (127.0.0.1) the connection is a tunnel first, which gets the source's own, longer timeout.
        var timeout = ViaGateway ? Math.Max(b.Timeout, 5) : Math.Clamp(b.Timeout, 2, 4);

        var states = await ProbeAllAsync(b, hosts, timeout, ct);
        if (states.Count == 0) return;   // nothing answers: the feed shows offline and keeps trying

        // Servers the pair names that this source doesn't know yet. Not through a gateway: there the configured
        // addresses are local forwarders, and the real addresses the servers report may not be reachable directly.
        var learned = new List<string>();
        if (!ViaGateway)
        {
            foreach (var st in states)
            {
                if (st.PeerHost is not { Length: > 0 } ph || ph.StartsWith('/')) continue;
                var entry = Entry(ph, st.PeerPort > 0 ? st.PeerPort : b.Port);
                if (!Contains(hosts, entry) && !Contains(learned, entry)) learned.Add(entry);
            }
        }
        var primary = PickPrimary(states, hosts);
        if (primary is null && learned.Count > 0)
        {
            states.AddRange(await ProbeAllAsync(b, learned, timeout, ct));
            primary = PickPrimary(states, hosts.Concat(learned).ToList());
        }

        var all = hosts.Concat(learned).ToList();
        var first = primary ?? states.Where(s => s.InRecovery).Select(s => s.Entry).FirstOrDefault(e => all.Contains(e)) ?? all[0];
        var order = new List<string> { first };
        order.AddRange(all.Where(h => h != first));

        var nb = new NpgsqlConnectionStringBuilder(_effective);
        if (order.Count > 1 || hosts.Count > 1)
        {
            nb.Host = string.Join(",", order);
            // On the primary: only ever the primary. Without one: whichever answers, read-only on the standby.
            nb.TargetSessionAttributes = primary is not null ? "primary" : "any";
            if (!_configured.Contains("Timeout", StringComparison.OrdinalIgnoreCase) && nb.Timeout > 5) nb.Timeout = 5;
        }
        OnStandby = primary is null && states.Any(s => s.InRecovery);
        var cs = nb.ConnectionString;
        if (cs == _effective) return;
        var old = _connectionString;
        _effective = cs;
        _connectionString = WithAppName(cs);
        if (old is not null) { try { NpgsqlConnection.ClearPool(new NpgsqlConnection(old)); } catch { } }
    }

    /// <summary>The primary to use: answers as primary; if several do, the newest timeline, then the configured order.</summary>
    public static string? PickPrimary(IEnumerable<ServerState> states, IReadOnlyList<string> order) =>
        states.Where(s => !s.InRecovery)
            .OrderByDescending(s => s.Timeline)
            .ThenBy(s => order.IndexOf(s.Entry) is var i && i < 0 ? int.MaxValue : i)
            .Select(s => s.Entry).FirstOrDefault();

    private async Task<List<ServerState>> ProbeAllAsync(NpgsqlConnectionStringBuilder b, IReadOnlyList<string> hosts, int timeout, CancellationToken ct)
    {
        var tasks = hosts.Select(h => ProbeAsync(b, h, timeout, ct)).ToList();
        var all = Task.WhenAll(tasks);
        // Once a primary has answered, give the others a moment (a second primary would be news), not their full timeout.
        var primaryAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var t in tasks) _ = t.ContinueWith(r => { if (r.IsCompletedSuccessfully && r.Result is { InRecovery: false }) primaryAnswered.TrySetResult(); }, TaskScheduler.Default);
        var settle = primaryAnswered.Task.ContinueWith(_ => Task.Delay(300, ct), TaskScheduler.Default).Unwrap();
        await Task.WhenAny(all, settle);
        ct.ThrowIfCancellationRequested();
        return tasks.Where(t => t.IsCompletedSuccessfully && t.Result is not null).Select(t => t.Result!).ToList();
    }

    private static async Task<ServerState?> ProbeAsync(NpgsqlConnectionStringBuilder b, string entry, int timeout, CancellationToken ct)
    {
        try
        {
            var pb = new NpgsqlConnectionStringBuilder(b.ConnectionString)
            {
                Host = entry, Pooling = false, Timeout = timeout, CommandTimeout = timeout + 2, TargetSessionAttributes = null,
            };
            if (string.IsNullOrEmpty(pb.ApplicationName)) pb.ApplicationName = "RemoteMan";
            await using var c = new NpgsqlConnection(pb.ConnectionString);
            await c.OpenAsync(ct);
            try
            {
                await using var cmd = new NpgsqlCommand("SELECT in_recovery, timeline, peer_host, peer_port FROM remoteman_admin.pair_status()", c);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                    return new ServerState(entry, r.GetBoolean(0), r.IsDBNull(1) ? 0 : r.GetInt32(1),
                        r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? 0 : r.GetInt32(3));
            }
            catch (PostgresException) { /* plain PostgreSQL, or a remoteman-db.sh from before pair_status */ }
            var standby = await InRecoveryAsync(c, ct);
            var primary = standby ? await PrimaryAddressAsync(c, ct) : null;
            return new ServerState(entry, standby, 0, primary?.Host, primary?.Port ?? 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    /// <summary>The servers of a connection string as "host:port", in order.</summary>
    public static List<string> HostEntries(NpgsqlConnectionStringBuilder b) =>
        (b.Host ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.StartsWith('/') ? h : HasPort(h) ? h : Entry(h, b.Port)).ToList();

    private static bool HasPort(string h) => h.Contains(':') && !h.StartsWith('[') && h.Count(ch => ch == ':') == 1 || h.Contains("]:");
    private static string Entry(string host, int port) => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]:{port}" : $"{host}:{port}";
    private static bool Contains(IEnumerable<string> list, string entry) =>
        list.Any(h => string.Equals(h, entry, StringComparison.OrdinalIgnoreCase));

    private static async Task<bool> InRecoveryAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_is_in_recovery()", c);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<(string Host, int Port)?> PrimaryAddressAsync(NpgsqlConnection c, CancellationToken ct)
    {
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT host, port FROM remoteman_admin.primary_address()", c);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct) && !r.IsDBNull(0) && r.GetString(0) is { Length: > 0 } host)
                return (host, r.IsDBNull(1) ? 5432 : r.GetInt32(1));
        }
        catch (PostgresException) { /* plain PostgreSQL, or a server set up before the function existed */ }
        return null;
    }

    /// <summary>
    /// The connection string with <paramref name="host"/> added after its own server(s), targeting the primary.
    /// Null when the primary is already in it, or when the string already chooses between servers itself.
    /// </summary>
    public static string? WithPrimary(string cs, string host, int port)
    {
        var b = new NpgsqlConnectionStringBuilder(cs);
        var hosts = (b.Host ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (hosts.Count == 0 || host.StartsWith('/')) return null;
        var entry = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        if (hosts.Any(h => string.Equals(h, entry, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(h, host, StringComparison.OrdinalIgnoreCase) && b.Port == port)) return null;
        // Keep the configured server(s) first with their own port, so this still works when it is promoted later.
        b.Host = string.Join(",", hosts.Select(h => h.Contains(':') && !h.StartsWith('[') && h.Count(ch => ch == ':') == 1 || h.Contains("]:") ? h : $"{h}:{b.Port}").Append(entry));
        b.TargetSessionAttributes = "primary";
        if (!cs.Contains("Timeout", StringComparison.OrdinalIgnoreCase)) b.Timeout = 5;
        return b.ConnectionString;
    }

    // Names the app in the server's login history (the admin page shows "RemoteMan 0.1.0" instead of nothing).
    private static string WithAppName(string cs)
    {
        try
        {
            var b = new NpgsqlConnectionStringBuilder(cs);
            if (string.IsNullOrEmpty(b.ApplicationName))
                b.ApplicationName = "RemoteMan " + (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "");
            // Pooled connections send a keepalive now and then, so one whose server went away (a reboot behind a
            // tunnel, where no reset ever arrives) is noticed and dropped instead of hanging the next query.
            if (b.KeepAlive == 0) b.KeepAlive = 30;
            return b.ConnectionString;
        }
        catch (ArgumentException)
        {
            return cs;
        }
    }

    protected override IEnumerable<string> SchemaStatements => PostgresSchema.Tables;

    protected override IEnumerable<(string, bool)> MigrationStatements => PostgresSchema.Migrations.Select(m => (m, false));

    protected override string? CurrentUserSql => "SELECT session_user";
    // A standby refuses every write with "read-only transaction": treated like a read-only login (work read-only,
    // stay online) rather than as a broken connection.
    protected override bool IsPermissionDenied(DbException ex) =>
        ex is PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.ReadOnlySqlTransaction };
    protected override bool IsServerReadOnly(DbException ex) =>
        ex is PostgresException { SqlState: PostgresErrorCodes.ReadOnlySqlTransaction };

    protected override string? ServerNowSql => "SELECT CAST(EXTRACT(EPOCH FROM clock_timestamp()) * 1000 AS BIGINT)";
    protected override string NextCounterSql(int id) => $"UPDATE remoteman_meta SET rev = rev + 1 WHERE id = {id} RETURNING rev";
    protected override string? AfterEntryWriteSql => $"SELECT pg_notify('{Channel}', 'e:' || @rev::text)";
    protected override string? AfterPresenceWriteSql => $"SELECT pg_notify('{Channel}', 'p')";
    protected override string? AfterChatWriteSql => $"SELECT pg_notify('{Channel}', 'c:' || @rev::text)";
    protected override string? AfterShareWriteSql => $"SELECT pg_notify('{Channel}', 's')";
    protected override string? ShareTableSql => PostgresSchema.Shares;

    protected override string? ChatFilesTableSql => PostgresSchema.ChatFiles;

    protected override string? SettingsTableSql => PostgresSchema.Settings;
    protected override string? AfterSettingsWriteSql => $"SELECT pg_notify('{Channel}', 'g')";

    // remoteman-db servers know who is an admin; a plain PostgreSQL server doesn't have the function.
    protected override async Task<bool?> IsServerAdminAsync(DbConnection c, CancellationToken ct)
    {
        try
        {
            await using var cmd = Cmd(c, "SELECT is_admin FROM remoteman_admin.me()");
            return await cmd.ExecuteScalarAsync(ct) is bool b ? b : null;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.UndefinedFunction
                                               or PostgresErrorCodes.InsufficientPrivilege)
        {
            return null;
        }
    }

    public override async Task StartChangeFeedAsync(CancellationToken ct = default)
    {
        // Slow safety-net poll in case a notification is missed during a reconnect.
        await base.StartChangeFeedAsync(ct);
        _listenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listenTask = Task.Run(() => ListenLoopAsync(_listenCts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            // A standby can't LISTEN ("cannot execute LISTEN during recovery"), and wouldn't hear the primary's
            // notifications anyway: on one, the change feed's poll keeps the list current instead.
            if (OnStandby)
            {
                // Look for a primary again now and then: the old one back, or the standby taking over.
                try { await Task.Delay(10_000, ct); await FollowPrimaryAsync(ct); }
                catch (OperationCanceledException) { return; }
                catch (Exception) { }
                continue;
            }
            try
            {
                var csb = new NpgsqlConnectionStringBuilder(_effective) { KeepAlive = 15, Pooling = false };
                await using var conn = new NpgsqlConnection(csb.ConnectionString);
                await conn.OpenAsync(ct);
                conn.Notification += (_, e) =>
                {
                    if (e.Payload.StartsWith("e:") && long.TryParse(e.Payload.AsSpan(2), out var rev))
                        RaiseChanged(new ChangeSignal(ChangeSignalKind.Entries, rev));
                    else if (e.Payload == "p")
                        RaiseChanged(new ChangeSignal(ChangeSignalKind.Presence));
                    else if (e.Payload.StartsWith("c:") && long.TryParse(e.Payload.AsSpan(2), out var seq))
                        RaiseChanged(new ChangeSignal(ChangeSignalKind.Chat, seq));
                    else if (e.Payload == "s")
                        RaiseChanged(new ChangeSignal(ChangeSignalKind.Shares));
                    else if (e.Payload == "g")
                        RaiseChanged(new ChangeSignal(ChangeSignalKind.Settings));
                };
                await using (var cmd = new NpgsqlCommand($"LISTEN {Channel}", conn)) await cmd.ExecuteNonQueryAsync(ct);
                // Catch up on anything that happened while we were not listening.
                failures = 0;
                SetConnected(true);
                RaiseChanged(new ChangeSignal(ChangeSignalKind.Entries));
                RaiseChanged(new ChangeSignal(ChangeSignalKind.Chat));
                while (!ct.IsCancellationRequested) await conn.WaitAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception)
            {
                // The listening connection dropped: reconnect at once (to the new primary, if this was a failover),
                // and only show offline when that fails too.
                try { await RecoverAsync(ct); } catch (OperationCanceledException) { return; } catch (Exception) { }
                if (++failures == 1) continue;
                SetConnected(false);
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        _listenCts?.Cancel();
        if (_listenTask is not null) { try { await _listenTask; } catch { } }
        await base.DisposeAsync();
    }
}
