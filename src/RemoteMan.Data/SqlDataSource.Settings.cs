using System.Data.Common;
using RemoteMan.Core.Storage;

namespace RemoteMan.Data;

/// <summary>
/// Settings the whole team shares (the Zabbix and Oxidized connections), one JSON row per setting in
/// <c>remoteman_settings</c>. On a server set up with remoteman-db the table belongs to postgres and a
/// trigger lets only admins change it; elsewhere anyone who can edit entries can change it.
/// </summary>
public abstract partial class SqlDataSource
{
    /// <summary>Creates <c>remoteman_settings</c> if it isn't there; null where shared settings aren't offered.</summary>
    protected virtual string? SettingsTableSql => null;
    /// <summary>Statement run after a setting changes (PostgreSQL: NOTIFY so everyone picks it up at once).</summary>
    protected virtual string? AfterSettingsWriteSql => null;
    /// <summary>Whether the server says this login is a RemoteMan admin; null when the server can't tell (no remoteman-db functions).</summary>
    protected virtual Task<bool?> IsServerAdminAsync(DbConnection c, CancellationToken ct) => Task.FromResult<bool?>(null);

    /// <summary>The settings table exists (created here, or by the server's setup).</summary>
    protected bool SettingsReady { get; private set; }
    public bool SupportsSettings => SettingsTableSql is not null && SettingsReady;
    public bool CanChangeSettings { get; private set; }

    private async Task InitializeSettingsAsync(DbConnection c, CancellationToken ct)
    {
        if (SettingsTableSql is not { } sql) return;
        SettingsReady = await EnsureTableAsync(c, "remoteman_settings", sql, ct);
        if (!SettingsReady) { CanChangeSettings = false; return; }
        // The baseline for change polling, taken now: left to the first poll, a change made between opening and that
        // poll would become the baseline and never be announced.
        try { _settingsStamp.StartAt(await StampAsync(c, "remoteman_settings", "updated_at", ct)); }
        catch (DbException) { }
        bool? admin = null;
        try { admin = await IsServerAdminAsync(c, ct); }
        catch (DbException) { }
        CanChangeSettings = admin ?? !IsReadOnly;
    }

    public async Task<IReadOnlyList<SharedSetting>> GetSettingsAsync(CancellationToken ct = default)
    {
        if (!SupportsSettings) return [];
        await using var c = await OpenAsync(ct);
        return await QueryAsync(c, "SELECT name, value, updated_at, updated_by FROM remoteman_settings",
            r => new SharedSetting(r.GetString(0), r.GetString(1), r.Time(2), r.TextOrNull(3)), ct);
    }

    public async Task PutSettingAsync(string name, string value, string user, CancellationToken ct = default)
    {
        if (!SupportsSettings) throw new NotSupportedException("This data source has no shared settings.");
        if (!CanChangeSettings) throw SettingsDenied();
        try { await PutSettingCoreAsync(name, value, DatabaseUser ?? user, ct); }
        // Not a connection problem, so it must not take the data source offline or fail over.
        catch (DbException ex) when (IsPermissionDenied(ex)) { CanChangeSettings = false; throw SettingsDenied(); }
    }

    private Exception SettingsDenied() => new UnauthorizedAccessException(
        $"Only database admins can change these settings{(DatabaseUser is { } u ? $" ({u} isn't one)" : "")}. Ask an admin, or have one give you Admin access in Data sources > Users.");

    private async Task PutSettingCoreAsync(string name, string value, string user, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await UpsertAsync(c, tx,
            "UPDATE remoteman_settings SET value=@value, updated_at=@at, updated_by=@by WHERE name=@name",
            "INSERT INTO remoteman_settings (name, value, updated_at, updated_by) VALUES (@name, @value, @at, @by)",
            [("@name", name), ("@value", value), ("@at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("@by", user)], ct);
        if (AfterSettingsWriteSql is { } notify) await ExecAsync(c, notify, ct, tx);
        await tx.CommitAsync(ct);
    }
}
