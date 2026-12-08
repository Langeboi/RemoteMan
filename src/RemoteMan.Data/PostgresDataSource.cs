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
    }

    public override string DisplayName => $"PostgreSQL ({new NpgsqlConnectionStringBuilder(_effective).Host})";
    public override DataSourceKind Kind => DataSourceKind.PostgreSql;

    protected override void ClearPool() { try { NpgsqlConnection.ClearPool((NpgsqlConnection)CreateConnection()); } catch { } }
    protected override DbConnection CreateConnection() => new NpgsqlConnection(_connectionString ??= WithAppName(_effective));

    private string? _connectionString;

    // The connection string in use: the configured one, or that plus the primary's address when the configured
    // server turned out to be the standby of a remoteman-db pair (see FindPrimaryAsync).
    private volatile string _effective;

    /// <summary>The server we are on is a standby (a read-only replica), and no primary could be reached.</summary>
    public bool OnStandby { get; private set; }

    protected override string ReadOnlyMessage => OnStandby
        ? $"{new NpgsqlConnectionStringBuilder(_effective).Host} is the standby copy of the database, which can only be read. " +
          "Add the primary server to the data source (Host=primary,standby) to make changes."
        : base.ReadOnlyMessage;

    public override async Task InitializeAsync(CancellationToken ct = default)
    {
        await FindPrimaryAsync(ct);
        await base.InitializeAsync(ct);
    }

    protected override async Task<bool> TryBecomeWritableAsync(CancellationToken ct)
    {
        if (!OnStandby) return false;
        await FindPrimaryAsync(ct);
        return !OnStandby;
    }

    /// <summary>
    /// A data source given only one server of a primary + standby pair works whichever one that is: on the standby
    /// (the only address typed in, or the old primary after a failover) every CREATE, INSERT and UPDATE fails with
    /// "read-only transaction", which used to take the whole data source offline. Here the standby is asked where
    /// its primary is (remoteman_admin.primary_address(), from remoteman-db.sh); when that server answers as primary,
    /// it is added and the connection targets the primary from then on, like a two-host connection string does.
    /// When there is no answer (an older server script, or the primary unreachable from this PC), the source stays
    /// on the standby and works read-only instead of offline.
    /// </summary>
    private async Task FindPrimaryAsync(CancellationToken ct)
    {
        await using var c = (NpgsqlConnection)await OpenAsync(ct);
        if (!await InRecoveryAsync(c, ct)) { OnStandby = false; return; }
        OnStandby = true;
        if (await PrimaryAddressAsync(c, ct) is not { } primary) return;
        if (WithPrimary(_effective, primary.Host, primary.Port) is not { } candidate) return;
        try
        {
            var test = new NpgsqlConnectionStringBuilder(WithAppName(candidate)) { Pooling = false };
            await using var pc = new NpgsqlConnection(test.ConnectionString);
            await pc.OpenAsync(ct);
            if (await InRecoveryAsync(pc, ct)) return;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException) { return; }
        _effective = candidate;
        _connectionString = null;
        OnStandby = false;
    }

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
                try { await Task.Delay(15_000, ct); } catch (OperationCanceledException) { return; }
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
                // The listening connection dropped: reconnect at once, and only show offline when that fails too.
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
