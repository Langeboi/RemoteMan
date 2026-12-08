using System.IO.Compression;
using RemoteMan.Core.Integrations.Oxidized;
using Xunit;

namespace RemoteMan.Tests;

public class OxidizedArchiveTests
{
    private static OxidizedNode Node(string name, string? group = "network") =>
        new(name, group, "10.0.0.1", "ios", "success", DateTimeOffset.UtcNow, null);

    [Fact]
    public void Names_are_safe_grouped_and_unique()
    {
        var names = OxidizedArchive.EntryNames([Node("sw01"), Node("SW01"), Node("fw:01", group: null), Node("..", group: "a/b")]);
        Assert.Equal(new[] { "network/sw01.txt", "network/SW01 (2).txt", "fw_01.txt", "a_b/_.txt" }, names);
    }

    [Fact]
    public async Task Zip_holds_each_config_and_lists_the_missing()
    {
        var nodes = new[] { Node("sw01"), Node("sw02"), Node("fw01", group: null) };
        using var ms = new MemoryStream();
        var result = await OxidizedArchive.WriteAsync(ms, nodes, (n, _) => n.Name switch
        {
            "sw01" => Task.FromResult("hostname sw01"),
            "sw02" => throw new OxidizedApiException("boom"),
            _ => Task.FromResult(""),
        });
        Assert.Equal(1, result.Saved);
        Assert.Equal(2, result.Failed.Count);

        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.Equal(new[] { "network/sw01.txt", "MISSING.txt" }, zip.Entries.Select(e => e.FullName).ToArray());
        using (var r = new StreamReader(zip.GetEntry("network/sw01.txt")!.Open())) Assert.Equal("hostname sw01", r.ReadToEnd());
        using (var r = new StreamReader(zip.GetEntry("MISSING.txt")!.Open()))
        {
            var missing = r.ReadToEnd();
            Assert.Contains("network/sw02 (10.0.0.1): boom", missing);
            Assert.Contains("fw01", missing);
        }
    }
}
