using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Data;
using Xunit;

namespace RemoteMan.Tests;

/// <summary>
/// Runs against a real PostgreSQL when REMOTEMAN_TEST_PG holds a connection string
/// (e.g. "Host=localhost;Database=rm;Username=lange;Password=pw"); otherwise does nothing.
/// </summary>
public class PostgresTests
{
    private static readonly string? Cs = Environment.GetEnvironmentVariable("REMOTEMAN_TEST_PG");

    /// <summary>Several people opening a brand-new database at once all get in. Uses its own empty schemas.</summary>
    [Fact]
    public async Task ManyCanOpenANewDatabaseAtTheSameMoment()
    {
        if (Cs is null) return;
        await using var admin = new Npgsql.NpgsqlConnection(Cs);
        await admin.OpenAsync();
        for (var round = 0; round < 5; round++)
        {
            var schema = "rm_race_" + Guid.NewGuid().ToString("N")[..8];
            await using (var create = new Npgsql.NpgsqlCommand($"CREATE SCHEMA {schema}", admin)) await create.ExecuteNonQueryAsync();
            var cs = new Npgsql.NpgsqlConnectionStringBuilder(Cs) { SearchPath = schema }.ConnectionString;
            var sources = Enumerable.Range(0, 8).Select(_ => new PostgresDataSource(cs, pollMs: 60_000)).ToList();
            try
            {
                await Task.WhenAll(sources.Select(s => Task.Run(() => s.InitializeAsync())));
                Assert.All(sources, s => Assert.True(!s.IsReadOnly && s.SupportsSharing && s.SupportsSettings && s.SupportsChatFiles));
                Assert.Empty(await sources[0].LoadAllAsync());
            }
            finally
            {
                foreach (var s in sources) await s.DisposeAsync();
                await using var drop = new Npgsql.NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task UsersAreDatabaseLoginsAndChangesArrivePushed()
    {
        if (Cs is null) return;
        await using var a = new EntryStore(new PostgresDataSource(Cs, pollMs: 60_000), "ignored-a", "pc1");
        await a.OpenAsync();
        await using var b = new EntryStore(new PostgresDataSource(Cs, pollMs: 60_000), "ignored-b", "pc2");
        await b.OpenAsync();

        var expectedUser = new Npgsql.NpgsqlConnectionStringBuilder(Cs).Username;
        Assert.Equal(expectedUser, a.User);

        var got = new TaskCompletionSource<Entry>(TaskCreationOptions.RunContinuationsAsynchronously);
        var name = "pg-" + Guid.NewGuid().ToString("N")[..8];
        b.EntriesChanged += (_, list) => { foreach (var e in list) if (e.Name == name) got.TrySetResult(e); };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var saved = await a.SaveAsync(new Entry { Kind = EntryKind.Ssh, Name = name, Endpoints = { new("10.0.0.1", 22) } });
        // Polling is set to 60 s, so arriving within 2 s proves LISTEN/NOTIFY delivered it.
        var seen = await got.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(expectedUser, seen.CreatedBy);
        Assert.Equal(expectedUser, seen.UpdatedBy);
        Assert.True(sw.ElapsedMilliseconds < 2000);

        await a.SetMyPresenceAsync(saved.Id, PresenceState.Editing);
        await Task.Delay(300);
        await b.SetMyPresenceAsync(null); // refreshes b's presence view
        Assert.Contains(b.Presence, p => p.EntryId == saved.Id && p.State == PresenceState.Editing);
        await a.DeleteAsync(saved.Id);
    }
}
