using System.Data.Common;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;

namespace RemoteMan.Data;

/// <summary>Who is viewing, editing or connected to what: one heartbeat row per user and machine.</summary>
public abstract partial class SqlDataSource
{
    public virtual bool SupportsPresence => true;
    protected virtual string? AfterPresenceWriteSql => null;

    /// <summary>The server's clock as Unix milliseconds (null = use this PC's clock).</summary>
    protected virtual string? ServerNowSql => null;

    private long _clockSkewMs;

    /// <summary>
    /// The server's clock minus this PC's, so presence is judged on one clock: a PC whose clock is half a minute
    /// off would otherwise see everyone (or be seen) as offline, since a heartbeat counts for 30 seconds.
    /// </summary>
    public TimeSpan ClockSkew => TimeSpan.FromMilliseconds(Interlocked.Read(ref _clockSkewMs));

    private async Task MeasureClockAsync(DbConnection c, CancellationToken ct)
    {
        if (ServerNowSql is not { } sql) return;
        try
        {
            var before = DateTimeOffset.UtcNow;
            var server = await LongAsync(c, sql, ct);
            var after = DateTimeOffset.UtcNow;
            var local = (before + (after - before) / 2).ToUnixTimeMilliseconds();
            Interlocked.Exchange(ref _clockSkewMs, server - local);
        }
        catch (DbException) { }
    }

    public async Task HeartbeatPresenceAsync(Presence p, CancellationToken ct = default)
    {
        // A login that may not write presence just doesn't show up as connected.
        try { await HeartbeatCoreAsync(p, ct); }
        catch (DbException ex) when (IsPermissionDenied(ex)) { }
    }

    private async Task HeartbeatCoreAsync(Presence p, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await UpsertAsync(c, tx,
            "UPDATE remoteman_presence SET entry_id=@entry, state=@state, last_seen=@seen WHERE user_name=@user AND machine=@machine",
            "INSERT INTO remoteman_presence (user_name, machine, entry_id, state, last_seen) VALUES (@user, @machine, @entry, @state, @seen)",
            [
                ("@user", p.User), ("@machine", p.Machine), ("@entry", p.EntryId.ToString()),
                ("@state", (int)p.State), ("@seen", (p.LastSeen + ClockSkew).ToUnixTimeMilliseconds()),
            ], ct);
        if (AfterPresenceWriteSql is { } notify) await ExecAsync(c, notify, ct, tx);
        await tx.CommitAsync(ct);
    }

    public async Task ClearPresenceAsync(string user, string machine, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        try { await ExecAsync(c, "DELETE FROM remoteman_presence WHERE user_name=@user AND machine=@machine", ct, null, ("@user", user), ("@machine", machine)); }
        catch (DbException ex) when (IsPermissionDenied(ex)) { }
    }

    public async Task<IReadOnlyList<Presence>> GetPresenceAsync(CancellationToken ct = default)
    {
        var skew = ClockSkew;
        var cutoff = (DateTimeOffset.UtcNow + skew - Presence.Ttl).ToUnixTimeMilliseconds();
        await using var c = await OpenAsync(ct);
        return await QueryAsync(c, "SELECT user_name, machine, entry_id, state, last_seen FROM remoteman_presence WHERE last_seen > @cutoff",
            r => new Presence(r.GetString(0), r.GetString(1), r.Id(2), (PresenceState)r.Int(3), r.Time(4) - skew), ct, ("@cutoff", cutoff));
    }
}
