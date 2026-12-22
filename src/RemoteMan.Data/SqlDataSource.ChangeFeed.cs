using System.Data.Common;
using RemoteMan.Core.Storage;

namespace RemoteMan.Data;

/// <summary>
/// Notices other people's changes by polling a few counters over one open connection, and keeps
/// <see cref="IsConnected"/> up to date while doing so.
/// </summary>
public abstract partial class SqlDataSource
{
    private readonly int _pollMs;
    private CancellationTokenSource? _feedCts;
    private Task? _feedTask;

    private readonly LastSeen _revision = new();
    private readonly LastSeen _presenceStamp = new();
    private readonly LastSeen _chatSeq = new();
    private readonly LastSeen _sharesStamp = new();
    private readonly LastSeen _settingsStamp = new();

    /// <summary>The last value of a counter, -1 before the first look. Safe when two poll loops overlap during a failover.</summary>
    private sealed class LastSeen
    {
        private long _value = -1;
        public long Exchange(long value) => Interlocked.Exchange(ref _value, value);
        public bool Moved(long value) => Exchange(value) != value;
        /// <summary>Sets the value to compare with, unless there was a look already.</summary>
        public void StartAt(long value) => Interlocked.CompareExchange(ref _value, value, -1);
    }

    public virtual Task StartChangeFeedAsync(CancellationToken ct = default)
    {
        _feedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _feedTask = Task.Run(() => PollLoopAsync(_pollMs, _feedCts.Token));
        return Task.CompletedTask;
    }

    private async Task PollLoopAsync(int intervalMs, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                while (!ct.IsCancellationRequested)
                {
                    await PollOnceAsync(c, ct);
                    failures = 0;
                    SetConnected(true);
                    await Task.Delay(intervalMs, ct);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) when (++failures == 1 && !ct.IsCancellationRequested)
            {
                // One dropped connection (a hiccup on the line or the gateway) isn't an outage: retry at once on a
                // fresh connection (on the new primary, when the server went away in a failover), and only show
                // offline when that fails too.
                try { await RecoverAsync(ct); await Task.Delay(200, ct); } catch (OperationCanceledException) { return; } catch (Exception) { }
            }
            catch (Exception)
            {
                SetConnected(false);
                // Server unreachable: back off, and look again for a server that answers (a standby that took over).
                try { await Task.Delay(Math.Min(intervalMs, 3000), ct); await RecoverAsync(ct); }
                catch (OperationCanceledException) { return; }
                catch (Exception) { }
            }
        }
    }

    /// <summary>Looks at each counter once; raises Changed for the ones that moved.</summary>
    private async Task PollOnceAsync(DbConnection c, CancellationToken ct)
    {
        var rev = await LongAsync(c, "SELECT rev FROM remoteman_meta WHERE id = 1", ct);
        if (_revision.Moved(rev)) RaiseChanged(new ChangeSignal(ChangeSignalKind.Entries, rev));

        if (SupportsChat)
        {
            try
            {
                if (await ScalarAsync(c, "SELECT rev FROM remoteman_meta WHERE id = 2", ct) is { } v)
                {
                    var seq = Convert.ToInt64(v);
                    if (_chatSeq.Moved(seq)) RaiseChanged(new ChangeSignal(ChangeSignalKind.Chat, seq));
                }
            }
            catch (DbException) { /* a database without chat tables yet: entries still sync */ }
        }

        if (_presenceStamp.Moved(await StampAsync(c, "remoteman_presence", "last_seen", ct)))
            RaiseChanged(new ChangeSignal(ChangeSignalKind.Presence));

        if (SupportsSharing)
        {
            try
            {
                if (_sharesStamp.Moved(await StampAsync(c, "remoteman_shares", "updated_at", ct)))
                    RaiseChanged(new ChangeSignal(ChangeSignalKind.Shares));
            }
            catch (DbException) { }
        }

        if (SupportsSettings)
        {
            try
            {
                var stamp = await StampAsync(c, "remoteman_settings", "updated_at", ct);
                var before = _settingsStamp.Exchange(stamp);
                // The settings were just read when the source opened, so the first look is not a change.
                if (before != -1 && stamp != before) RaiseChanged(new ChangeSignal(ChangeSignalKind.Settings));
            }
            catch (DbException) { }
        }
    }

    /// <summary>A number that changes when a row is added, removed or touched, for tables without a counter of their own.</summary>
    private static Task<long> StampAsync(DbConnection c, string table, string timeColumn, CancellationToken ct) =>
        LongAsync(c, $"SELECT COALESCE(MAX({timeColumn}), 0) + COUNT(*) FROM {table}", ct);

    public virtual async ValueTask DisposeAsync()
    {
        _feedCts?.Cancel();
        if (_feedTask is not null) { try { await _feedTask; } catch { } }
        _feedCts?.Dispose();
    }
}
