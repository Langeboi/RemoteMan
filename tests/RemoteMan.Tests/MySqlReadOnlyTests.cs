using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Data;
using Xunit;

namespace RemoteMan.Tests;

/// <summary>
/// A login with only SELECT on a real MySQL or MariaDB (REMOTEMAN_TEST_MYSQL, a login that may create tables, and
/// REMOTEMAN_TEST_MYSQL_RO, a read-only login on the same database); skipped otherwise.
/// </summary>
public class MySqlReadOnlyTests
{
    private static readonly string? Cs = Environment.GetEnvironmentVariable("REMOTEMAN_TEST_MYSQL");
    private static readonly string? ReadOnlyCs = Environment.GetEnvironmentVariable("REMOTEMAN_TEST_MYSQL_RO");

    [Fact]
    public async Task AReadOnlyLoginOpensAndReadsButCantSave()
    {
        if (Cs is null || ReadOnlyCs is null) return;
        await using var editor = new MySqlDataSource(Cs);
        await editor.InitializeAsync();
        var saved = await editor.SaveAsync(new Entry { Id = Guid.NewGuid(), Kind = EntryKind.Ssh, Name = "router" }, "me");

        await using var reader = new MySqlDataSource(ReadOnlyCs);
        await reader.InitializeAsync();
        Assert.True(reader.IsReadOnly);
        Assert.False(reader.CanChangeSettings);
        Assert.Contains(await reader.LoadAllAsync(), e => e.Id == saved.Id);
        // Refused with an explanation, not as a broken connection (which would take the source offline).
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.SaveAsync(saved, "me"));
        await reader.HeartbeatPresenceAsync(new Presence("reader", "pc", saved.Id, PresenceState.Viewing, DateTimeOffset.UtcNow));
        await reader.ClearPresenceAsync("reader", "pc");

        Assert.False(editor.IsReadOnly);
        await editor.DeleteAsync(saved.Id, "me");
    }
}
