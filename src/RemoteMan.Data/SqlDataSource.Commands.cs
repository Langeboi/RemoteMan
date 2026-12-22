using System.Data.Common;

namespace RemoteMan.Data;

/// <summary>
/// The few ways this class talks to a database. Every helper owns its command and reader, so callers only
/// hold a connection (and a transaction, when the statement is part of one).
/// </summary>
public abstract partial class SqlDataSource
{
    protected static DbCommand Cmd(DbConnection c, string sql, DbTransaction? tx = null, params (string, object?)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    /// <summary>Runs a statement; returns the number of rows it touched.</summary>
    private static async Task<int> ExecAsync(DbConnection c, string sql, CancellationToken ct, DbTransaction? tx = null, params (string, object?)[] args)
    {
        await using var cmd = Cmd(c, sql, tx, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The first column of the first row; null when there is no row or the value is NULL.</summary>
    private static async Task<object?> ScalarAsync(DbConnection c, string sql, CancellationToken ct, DbTransaction? tx = null, params (string, object?)[] args)
    {
        await using var cmd = Cmd(c, sql, tx, args);
        return await cmd.ExecuteScalarAsync(ct) is { } v and not DBNull ? v : null;
    }

    /// <summary>Like <see cref="ScalarAsync"/>, for a query that always returns a number (a counter, a COUNT).</summary>
    private static async Task<long> LongAsync(DbConnection c, string sql, CancellationToken ct, DbTransaction? tx = null, params (string, object?)[] args) =>
        Convert.ToInt64(await ScalarAsync(c, sql, ct, tx, args));

    /// <summary>Every row of a query, mapped with <paramref name="map"/>.</summary>
    private static async Task<List<T>> QueryAsync<T>(DbConnection c, string sql, Func<DbDataReader, T> map, CancellationToken ct, params (string, object?)[] args)
    {
        await using var cmd = Cmd(c, sql, null, args);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await r.ReadAsync(ct)) list.Add(map(r));
        return list;
    }

    /// <summary>
    /// Updates a row, or inserts it if it isn't there (portable across all four dialects). Both statements get the
    /// same <paramref name="args"/>. True when the row is new.
    /// </summary>
    private static async Task<bool> UpsertAsync(DbConnection c, DbTransaction tx, string update, string insert, (string, object?)[] args, CancellationToken ct)
    {
        if (await ExecAsync(c, update, ct, tx, args) > 0) return false;
        await ExecAsync(c, insert, ct, tx, args);
        return true;
    }

    /// <summary>
    /// Creates a table that not every login may create. True when it exists afterwards: made here, or earlier by
    /// someone with more rights.
    /// </summary>
    private static async Task<bool> EnsureTableAsync(DbConnection c, string table, string createSql, CancellationToken ct)
    {
        try { await ExecAsync(c, createSql, ct); return true; }
        catch (DbException) { }
        try { await ScalarAsync(c, $"SELECT COUNT(*) FROM {table} WHERE 1 = 0", ct); return true; }
        catch (DbException) { return false; }
    }
}

/// <summary>Column types the four databases store differently: ids are text, times Unix milliseconds, flags numbers.</summary>
internal static class DbReaderColumns
{
    public static Guid Id(this DbDataReader r, int i) => Guid.Parse(r.GetString(i));
    public static int Int(this DbDataReader r, int i) => Convert.ToInt32(r.GetValue(i));
    public static long Long(this DbDataReader r, int i) => Convert.ToInt64(r.GetValue(i));
    public static bool Flag(this DbDataReader r, int i) => r.Int(i) != 0;
    public static DateTimeOffset Time(this DbDataReader r, int i) => DateTimeOffset.FromUnixTimeMilliseconds(r.Long(i));
    public static string? TextOrNull(this DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
