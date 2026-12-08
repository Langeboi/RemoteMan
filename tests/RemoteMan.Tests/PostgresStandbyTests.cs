using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Data;
using Xunit;

namespace RemoteMan.Tests;

/// <summary>
/// Runs against a real primary + standby pair when the environment names the standby only:
/// REMOTEMAN_TEST_PG_STANDBY when the pair has remoteman_admin.primary_address() and the primary is reachable,
/// REMOTEMAN_TEST_PG_STANDBY_ALONE when it hasn't (an older remoteman-db.sh). Otherwise does nothing.
/// </summary>
public class PostgresStandbyTests
{
    [Fact]
    public async Task StandbyAddressFindsThePrimaryAndCanSave()
    {
        if (Environment.GetEnvironmentVariable("REMOTEMAN_TEST_PG_STANDBY") is not { } cs) return;
        var source = new PostgresDataSource(cs, pollMs: 60_000);
        await using var store = new EntryStore(source, "ignored", "pc1");
        await store.OpenAsync();

        Assert.True(store.IsOnline, store.LastError);
        Assert.False(source.OnStandby);
        Assert.False(source.IsReadOnly);
        Assert.Contains(",", source.DisplayName);   // the primary was added to the standby's address
        var saved = await store.SaveAsync(new Entry { Kind = EntryKind.Ssh, Name = "standby-" + Guid.NewGuid().ToString("N")[..8], Endpoints = { new("10.0.0.1", 22) } });
        Assert.True(saved.Revision > 0);
    }

    [Fact]
    public async Task StandbyWithoutAPrimaryWorksReadOnlyInsteadOfOffline()
    {
        if (Environment.GetEnvironmentVariable("REMOTEMAN_TEST_PG_STANDBY_ALONE") is not { } cs) return;
        var source = new PostgresDataSource(cs, pollMs: 60_000);
        await using var store = new EntryStore(source, "ignored", "pc1");
        await store.OpenAsync();

        Assert.True(store.IsOnline, store.LastError);
        Assert.True(source.OnStandby);
        Assert.True(source.IsReadOnly);
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.SaveAsync(new Entry { Kind = EntryKind.Ssh, Name = "nope", Endpoints = { new("10.0.0.1", 22) } }));
        Assert.Contains("standby", ex.Message);
        await Task.Delay(TimeSpan.FromSeconds(12));   // a heartbeat and the change feed ran on the standby
        Assert.True(store.IsOnline, store.LastError);
    }
}
