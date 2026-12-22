using System.Text.Json;
using RemoteMan.Core.Sharing;

namespace RemoteMan.Data;

/// <summary>Shared-session invites (<c>remoteman_shares</c>): short-lived rows that tell a teammate how to join.</summary>
public abstract partial class SqlDataSource
{
    /// <summary>Creates <c>remoteman_shares</c> if it isn't there; null where sharing isn't offered.</summary>
    protected virtual string? ShareTableSql => null;
    /// <summary>Statement run after an invite changes (PostgreSQL: NOTIFY so the invitee sees it at once).</summary>
    protected virtual string? AfterShareWriteSql => null;

    /// <summary>The invites table exists (created here, or by someone with more rights).</summary>
    protected bool SharesReady { get; private set; }
    public virtual bool SupportsSharing => ShareTableSql is not null && SharesReady;

    public async Task PutShareInviteAsync(ShareInvite i, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Old invites are only clutter: anything that expired an hour ago goes.
        await ExecAsync(c, "DELETE FROM remoteman_shares WHERE expires_at < @old", ct, tx, ("@old", now - 3_600_000));
        await UpsertAsync(c, tx,
            "UPDATE remoteman_shares SET invitee=@invitee, host_user=@host, state=@state, updated_at=@at, expires_at=@exp, payload=@payload WHERE id=@id",
            "INSERT INTO remoteman_shares (id, invitee, host_user, state, updated_at, expires_at, payload) VALUES (@id, @invitee, @host, @state, @at, @exp, @payload)",
            [
                ("@id", i.Id.ToString()), ("@invitee", i.Invitee), ("@host", i.HostUser), ("@state", (int)i.State),
                ("@at", now), ("@exp", i.ExpiresAt.ToUnixTimeMilliseconds()), ("@payload", i.ToPayload()),
            ], ct);
        if (AfterShareWriteSql is { } notify) await ExecAsync(c, notify, ct, tx);
        await tx.CommitAsync(ct);
    }

    public async Task SetShareInviteStateAsync(Guid inviteId, ShareInviteState state, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await ExecAsync(c, "UPDATE remoteman_shares SET state=@state, updated_at=@at WHERE id=@id", ct, tx,
            ("@state", (int)state), ("@at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("@id", inviteId.ToString()));
        if (AfterShareWriteSql is { } notify) await ExecAsync(c, notify, ct, tx);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ShareInvite>> GetShareInvitesAsync(CancellationToken ct = default)
    {
        if (!SupportsSharing) return [];
        await using var c = await OpenAsync(ct);
        var rows = await QueryAsync(c, "SELECT id, invitee, host_user, state, expires_at, payload FROM remoteman_shares WHERE expires_at > @now",
            r =>
            {
                try { return ShareInvite.FromRow(r.Id(0), r.GetString(1), r.GetString(2), r.Int(3), r.Long(4), r.TextOrNull(5)); }
                catch (JsonException) { return null; }   // an invite this version can't read
            }, ct, ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return rows.OfType<ShareInvite>().ToList();
    }
}
