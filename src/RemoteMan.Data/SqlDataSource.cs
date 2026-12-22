using System.Data;
using System.Data.Common;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;

namespace RemoteMan.Data;

/// <summary>
/// Shared implementation for every SQL backend. Design choices that keep sync fast:
/// <list type="bullet">
/// <item>One table, one indexed <c>revision</c> column. "What changed?" is a range scan.</item>
/// <item>Revisions come from a one-row counter (<c>remoteman_meta</c>) updated inside the
/// write transaction. The row lock is held until commit, so revisions become visible in
/// order and a reader can never skip a change that commits late.</item>
/// <item>Deletes are soft (tombstones) so they propagate like any other change.</item>
/// <item>Clients detect changes by NOTIFY (PostgreSQL) or by polling that single counter
/// row, which costs well under a millisecond.</item>
/// </list>
/// </summary>
public abstract partial class SqlDataSource : IDataSource
{
    protected readonly string ConnectionString;

    protected SqlDataSource(string connectionString, int pollMs)
    {
        ConnectionString = connectionString;
        _pollMs = Math.Max(100, pollMs);
    }

    public abstract string DisplayName { get; }
    public abstract DataSourceKind Kind { get; }

    public event EventHandler<ChangeSignal>? Changed;
    protected void RaiseChanged(ChangeSignal s) => Changed?.Invoke(this, s);

    private int _connected = 1;
    public bool IsConnected => Volatile.Read(ref _connected) == 1;
    public event EventHandler<bool>? ConnectionChanged;
    protected void SetConnected(bool value)
    {
        if (Interlocked.Exchange(ref _connected, value ? 1 : 0) != (value ? 1 : 0)) ConnectionChanged?.Invoke(this, value);
    }

    protected abstract DbConnection CreateConnection();
    /// <summary>Drops this source's idle pooled connections (after one broke, the others may be stale too).</summary>
    protected virtual void ClearPool() { }

    /// <summary>
    /// A connection to the server failed: get ready for the next attempt. By default the pool is dropped; a source with
    /// more than one server (a PostgreSQL primary + standby) also finds out which one to use now.
    /// </summary>
    protected virtual Task RecoverAsync(CancellationToken ct)
    {
        ClearPool();
        return Task.CompletedTask;
    }
    protected abstract IEnumerable<string> SchemaStatements { get; }
    /// <summary>Statement that increments a counter row of remoteman_meta (1 = entry revisions, 2 = chat messages) and returns the new value.</summary>
    protected abstract string NextCounterSql(int id);
    protected string NextRevisionSql => NextCounterSql(1);
    protected virtual string? AfterEntryWriteSql => null;

    protected async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        var c = CreateConnection();
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>Query returning the login name of the current connection; null when the source has no logins.</summary>
    protected virtual string? CurrentUserSql => null;

    /// <summary>Idempotent upgrades for databases created by older versions. Errors are ignored where flagged.</summary>
    protected virtual IEnumerable<(string Sql, bool IgnoreErrors)> MigrationStatements => [];

    public string? DatabaseUser { get; private set; }

    /// <summary>True when the server refused a write because of the login's rights (a read-only login).</summary>
    protected virtual bool IsPermissionDenied(DbException ex) => false;

    /// <summary>
    /// True when the write was refused because the server itself only reads (a standby), not because of the login:
    /// after a failover the connection may still be on the old primary, so the source looks for the new one and retries.
    /// </summary>
    protected virtual bool IsServerReadOnly(DbException ex) => false;

    /// <summary>The last refused write was refused by the server (a standby), not because of the login's rights.</summary>
    protected bool ReadOnlyBecauseOfServer { get; private set; }

    /// <summary>The login can read but not change anything; known after <see cref="InitializeAsync"/>.</summary>
    public bool IsReadOnly { get; private set; }

    private Exception ReadOnlyError() => new UnauthorizedAccessException(ReadOnlyMessage);

    /// <summary>What a save on a read-only source says.</summary>
    protected virtual string ReadOnlyMessage =>
        $"Your database login{(DatabaseUser is { } u ? $" ({u})" : "")} can only read. Ask whoever runs the database for edit rights.";

    /// <summary>
    /// Called before a save is refused as read-only: a source that is read-only because of where it connected
    /// (a standby) may find a writable server since. True when writes work now.
    /// </summary>
    protected virtual Task<bool> TryBecomeWritableAsync(CancellationToken ct) => Task.FromResult(false);

    public virtual async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await MeasureClockAsync(c, ct);
        // A read-only login can't create or upgrade the tables. That's fine as long as they exist:
        // it then works read-only. If they don't exist yet, someone with edit rights has to connect first.
        var denied = false;
        foreach (var sql in SchemaStatements)
        {
            try { await SetUpAsync(c, sql, ct); }
            catch (DbException ex) when (IsPermissionDenied(ex)) { denied = true; }
        }
        foreach (var (sql, ignore) in MigrationStatements)
        {
            try { await SetUpAsync(c, sql, ct); }
            catch (DbException ex) when (ignore || IsPermissionDenied(ex)) { denied |= !ignore; }
        }
        if (ShareTableSql is { } shares) SharesReady = await EnsureTableAsync(c, "remoteman_shares", shares, ct);
        // Throws if the tables aren't there (or can't be read).
        if (denied) await ScalarAsync(c, "SELECT COUNT(*) FROM remoteman_meta", ct);
        IsReadOnly = denied;
        if (CurrentUserSql is { } who) DatabaseUser = (await ScalarAsync(c, who, ct))?.ToString();
        await InitializeSettingsAsync(c, ct);
        await InitializeChatFilesAsync(c, ct);
    }

    /// <summary>
    /// Whether a set-up statement failed only because another client was making the same table at that moment.
    /// </summary>
    protected virtual bool IsSetUpRace(DbException ex) => false;

    /// <summary>
    /// Runs one set-up statement. They all do nothing when their work is done already, so after losing a race with
    /// another client the statement is simply run again.
    /// </summary>
    private async Task SetUpAsync(DbConnection c, string sql, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await ExecAsync(c, sql, ct); return; }
            catch (DbException ex) when (attempt < 5 && IsSetUpRace(ex)) { await Task.Delay(50 * attempt, ct); }
        }
    }

    private const string SelectColumns = "id, parent_id, kind, name, payload, revision, updated_at, updated_by, deleted, created_at, created_by";

    public async Task<IReadOnlyList<Entry>> LoadAllAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await QueryAsync(c, $"SELECT {SelectColumns} FROM remoteman_entries WHERE deleted = 0", ReadEntry, ct);
    }

    public async Task<IReadOnlyList<Entry>> GetChangesAsync(long sinceRevision, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await QueryAsync(c, $"SELECT {SelectColumns} FROM remoteman_entries WHERE revision > @rev ORDER BY revision", ReadEntry, ct, ("@rev", sinceRevision));
    }

    /// <summary>One row of <see cref="SelectColumns"/>.</summary>
    private static Entry ReadEntry(DbDataReader r)
    {
        var e = new Entry
        {
            Id = r.Id(0),
            ParentId = r.IsDBNull(1) ? null : r.Id(1),
            Kind = (EntryKind)r.Int(2),
            Name = r.GetString(3),
            Revision = r.Long(5),
            UpdatedAt = r.Time(6),
            UpdatedBy = r.TextOrNull(7),
            Deleted = r.Flag(8),
            CreatedAt = r.IsDBNull(9) ? null : r.Time(9),
            CreatedBy = r.TextOrNull(10),
        };
        EntryJson.ApplyPayload(e, r.TextOrNull(4));
        return e;
    }

    public async Task<Entry> SaveAsync(Entry entry, string user, long? expectedRevision = null, CancellationToken ct = default)
    {
        if (IsReadOnly)
        {
            if (!await TryBecomeWritableAsync(ct)) throw ReadOnlyError();
            IsReadOnly = false;
        }
        try { return await SaveCoreAsync(entry, user, expectedRevision, ct); }
        // Not a connection problem, so it must not take the data source offline.
        catch (DbException ex) when (IsPermissionDenied(ex))
        {
            ReadOnlyBecauseOfServer = IsServerReadOnly(ex);
            // The server turned read-only under us (the old primary of a pair after a failover): follow the new
            // primary and save there, instead of turning read-only for the rest of the session.
            if (ReadOnlyBecauseOfServer && await TryBecomeWritableAsync(ct))
            {
                try
                {
                    var saved = await SaveCoreAsync(entry, user, expectedRevision, ct);
                    ReadOnlyBecauseOfServer = false;
                    return saved;
                }
                catch (DbException again) when (IsPermissionDenied(again)) { ReadOnlyBecauseOfServer = IsServerReadOnly(again); }
            }
            IsReadOnly = true;
            throw ReadOnlyError();
        }
    }

    private async Task<Entry> SaveCoreAsync(Entry entry, string user, long? expectedRevision, CancellationToken ct)
    {
        // On a shared server, the login the server reports is who made the change.
        user = DatabaseUser ?? user;
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var rev = await LongAsync(c, NextRevisionSql, ct, tx);

        if (expectedRevision is { } expected
            && await ScalarAsync(c, "SELECT revision FROM remoteman_entries WHERE id = @id", ct, tx, ("@id", entry.Id.ToString())) is { } current
            && Convert.ToInt64(current) is var actual && actual != expected)
            throw new ConcurrencyException(entry.Id, expected, actual);

        var now = DateTimeOffset.UtcNow;
        var isNew = await UpsertAsync(c, tx,
            "UPDATE remoteman_entries SET parent_id=@parent, kind=@kind, name=@name, payload=@payload, revision=@rev, updated_at=@at, updated_by=@by, deleted=@del WHERE id=@id",
            "INSERT INTO remoteman_entries (id, parent_id, kind, name, payload, revision, updated_at, updated_by, deleted, created_at, created_by) VALUES (@id, @parent, @kind, @name, @payload, @rev, @at, @by, @del, @at, @by)",
            [
                ("@id", entry.Id.ToString()), ("@parent", entry.ParentId?.ToString()), ("@kind", (int)entry.Kind),
                ("@name", entry.Name), ("@payload", EntryJson.ToPayload(entry)), ("@rev", rev),
                ("@at", now.ToUnixTimeMilliseconds()), ("@by", user), ("@del", entry.Deleted ? 1 : 0),
            ], ct);
        if (AfterEntryWriteSql is { } notify) await ExecAsync(c, notify, ct, tx, ("@rev", rev));
        await tx.CommitAsync(ct);

        var saved = EntryStore.Clone(entry);
        saved.Revision = rev;
        saved.UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds());
        saved.UpdatedBy = user;
        if (isNew) { saved.CreatedAt = saved.UpdatedAt; saved.CreatedBy = user; }
        return saved;
    }

    public async Task DeleteAsync(Guid id, string user, CancellationToken ct = default)
    {
        // Tombstone the entry and everything under it.
        var all = await LoadAllAsync(ct);
        var doomed = new HashSet<Guid> { id };
        bool grew;
        do
        {
            grew = false;
            foreach (var e in all)
                if (e.ParentId is { } p && doomed.Contains(p) && doomed.Add(e.Id)) grew = true;
        } while (grew);

        foreach (var e in all.Where(e => doomed.Contains(e.Id)))
        {
            e.Deleted = true;
            await SaveAsync(e, user, null, ct);
        }
    }
}
