using Npgsql;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Data;
using Xunit;
using S = RemoteMan.Data.PostgresDataSource.ServerState;

namespace RemoteMan.Tests;

/// <summary>Following the primary of a remoteman-db pair after a failover (PostgresDataSource.FollowPrimaryAsync).</summary>
public class PostgresFailoverTests
{
    private static readonly List<string> Order = ["10.0.0.11:5432", "10.0.0.12:5432"];

    [Fact]
    public void ThePrimaryIsTheServerThatIsNotInRecovery()
    {
        var states = new[] { new S("10.0.0.11:5432", true, 2, null, 0), new S("10.0.0.12:5432", false, 2, null, 0) };
        Assert.Equal("10.0.0.12:5432", PostgresDataSource.PickPrimary(states, Order));
    }

    [Fact]
    public void NoPrimaryWhenOnlyStandbysAnswer() =>
        Assert.Null(PostgresDataSource.PickPrimary([new S("10.0.0.11:5432", true, 3, null, 0)], Order));

    [Fact]
    public void TwoPrimariesTheNewerTimelineWins()
    {
        // The old primary came back before it noticed the takeover: the one that took over has the newer timeline.
        var states = new[] { new S("10.0.0.11:5432", false, 2, null, 0), new S("10.0.0.12:5432", false, 3, null, 0) };
        Assert.Equal("10.0.0.12:5432", PostgresDataSource.PickPrimary(states, Order));
    }

    [Fact]
    public void SameTimelineFallsBackToTheConfiguredOrder()
    {
        var states = new[] { new S("10.0.0.12:5432", false, 2, null, 0), new S("10.0.0.11:5432", false, 2, null, 0) };
        Assert.Equal("10.0.0.11:5432", PostgresDataSource.PickPrimary(states, Order));
    }

    [Theory]
    [InlineData("Host=pg1,pg2:5433;Port=5432", "pg1:5432|pg2:5433")]
    [InlineData("Host=10.0.0.11", "10.0.0.11:5432")]
    [InlineData("Host=127.0.0.1:50123,127.0.0.1:50124", "127.0.0.1:50123|127.0.0.1:50124")]
    [InlineData("Host=::1,[fd00::2],[fd00::3]:5433", "[::1]:5432|[fd00::2]:5432|[fd00::3]:5433")]
    [InlineData("Host=/var/run/postgresql", "/var/run/postgresql")]
    public void HostListKeepsEachServersPort(string cs, string expected) =>
        Assert.Equal(expected, string.Join("|", PostgresHosts.Entries(new NpgsqlConnectionStringBuilder(cs))));

    /// <summary>
    /// With a real server (REMOTEMAN_TEST_PG): a data source whose first server is down opens straight away on the
    /// one that answers, and puts it first, instead of waiting out the dead one on every new connection.
    /// </summary>
    [Fact]
    public async Task ADeadFirstServerIsSkippedAndMovedBack()
    {
        if (Environment.GetEnvironmentVariable("REMOTEMAN_TEST_PG") is not { } cs) return;
        var b = new NpgsqlConnectionStringBuilder(cs);
        var live = PostgresHosts.Entries(b)[0];
        b.Host = "127.0.0.1:1," + live;   // nothing listens on port 1
        b.TargetSessionAttributes = "primary";
        var source = new PostgresDataSource(b.ConnectionString, pollMs: 60_000);
        await using var store = new EntryStore(source, "ignored", "pc1");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await store.OpenAsync();

        Assert.True(store.IsOnline, store.LastError);
        Assert.StartsWith($"PostgreSQL ({live},127.0.0.1:1", source.DisplayName);
        Assert.False(source.OnStandby);
        var saved = await store.SaveAsync(new Entry { Kind = EntryKind.Ssh, Name = "follow-" + Guid.NewGuid().ToString("N")[..8], Endpoints = { new("10.0.0.1", 22) } });
        Assert.True(saved.Revision > 0);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }
}
