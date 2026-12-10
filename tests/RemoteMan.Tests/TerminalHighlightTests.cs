using System.Text.RegularExpressions;
using RemoteMan.Core.Terminal;
using Xunit;

namespace RemoteMan.Tests;

public class TerminalHighlightTests
{
    private static IReadOnlyList<HighlightRule> Everything => TerminalHighlight.Enabled("Everything");

    private static List<(string Text, string Rule)> Found(string line, IReadOnlyList<HighlightRule>? rules = null) =>
        TerminalHighlight.Spans(line, rules ?? Everything).Select(s => (line.Substring(s.Start, s.Length), s.Rule.Id)).ToList();

    [Fact]
    public void Patterns_compile_without_capturing_groups()
    {
        // The terminal page joins the rules into one expression and tells them apart by group number.
        foreach (var r in TerminalHighlight.Presets.SelectMany(p => p.Available).Distinct())
        {
            var re = new Regex(r.Pattern);
            Assert.True(re.GetGroupNumbers().Length == 1, $"{r.Id} has a capturing group");
            Assert.DoesNotContain("(?<", r.Pattern.Replace("(?<!", "").Replace("(?<=", ""));
        }
        Assert.Equal(TerminalHighlight.Rules.Length, TerminalHighlight.Rules.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void Presets_name_real_rules()
    {
        var ids = TerminalHighlight.Rules.Select(r => r.Id).ToHashSet();
        foreach (var p in TerminalHighlight.Presets) Assert.All(p.Rules, id => Assert.Contains(id, ids));
        Assert.Empty(TerminalHighlight.Enabled("Off"));
        Assert.Equal(TerminalHighlight.DefaultPreset, TerminalHighlight.FindPreset("no such preset").Name);
        foreach (var p in TerminalHighlight.Presets)
            Assert.Equal(p.Available.Count, p.Available.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void New_installs_start_with_highlighting_off()
    {
        Assert.Equal("Off", TerminalHighlight.DefaultPreset);
        Assert.Empty(TerminalHighlight.Enabled(null));
    }

    [Fact]
    public void MobaXterm_standard_keywords()
    {
        var moba = TerminalHighlight.Enabled("MobaXterm");
        var f = Found("error: localhost 192.168.1.10 failed, warning: not found; ok, enabled. loading https://x.y/z null", moba);
        Assert.Contains(("error", "moba-error"), f);
        Assert.Contains(("failed", "moba-error"), f);
        Assert.Contains(("localhost", "moba-address"), f);
        Assert.Contains(("192.168.1.10", "moba-address"), f);
        Assert.Contains(("not found", "moba-warning"), f);
        Assert.Contains(("ok", "moba-ok"), f);
        Assert.Contains(("loading", "moba-info"), f);
        Assert.Contains(("https://x.y/z", "moba-url"), f);
        Assert.Contains(("null", "moba-address"), f);
    }

    [Fact]
    public void MobaXterm_cisco()
    {
        var cisco = TerminalHighlight.Enabled("MobaXterm Cisco");
        Assert.Contains(("! uplink to core", "moba-comment"), Found("! uplink to core", cisco));
        var f = Found("interface Gi1/0/24 no shutdown Vlan10 is up, line protocol is down 001a.2b3c.4d5e show ip address", cisco);
        Assert.Contains(("interface", "moba-config"), f);
        Assert.Contains(("Gi1/0/24", "moba-names"), f);
        Assert.Contains(("no", "moba-command"), f);
        Assert.Contains(("shutdown", "moba-down"), f);
        Assert.Contains(("Vlan10", "moba-names"), f);
        Assert.Contains(("up", "moba-up"), f);
        Assert.Contains(("down", "moba-down"), f);
        Assert.Contains(("001a.2b3c.4d5e", "moba-names"), f);
        Assert.Contains(("ip address", "moba-command"), f);
    }

    [Fact]
    public void Overrides_switch_rules_on_and_off()
    {
        var rules = TerminalHighlight.Enabled("Standard", new Dictionary<string, bool> { ["number"] = true, ["path"] = false });
        Assert.Contains(rules, r => r.Id == "number");
        Assert.DoesNotContain(rules, r => r.Id == "path");
    }

    [Fact]
    public void Colours_syslog_line()
    {
        var f = Found("Dec  9 10:48:01 host sshd: error: Connection refused from 192.168.1.10 port 22");
        Assert.Contains(("Dec  9 10:48:01", "datetime"), f);
        Assert.Contains(("error", "error"), f);
        Assert.Contains(("refused", "error"), f);
        Assert.Contains(("192.168.1.10", "ipv4"), f);
    }

    [Fact]
    public void Colours_network_device_output()
    {
        var net = TerminalHighlight.Enabled("Network devices");
        var f = Found("Gi1/0/2  notconnect  Te1/1/1 err-disabled administratively down, GigabitEthernet1/0/24 is up", net);
        Assert.Contains(("Gi1/0/2", "interface"), f);
        Assert.Contains(("notconnect", "down"), f);
        Assert.Contains(("Te1/1/1", "interface"), f);
        Assert.Contains(("err-disabled", "down"), f);
        Assert.Contains(("administratively down", "down"), f);
        Assert.Contains(("GigabitEthernet1/0/24", "interface"), f);
        Assert.Contains(("up", "up"), f);
    }

    [Fact]
    public void Colours_addresses()
    {
        var f = Found("fe80::1/64 2001:db8::/32 00:1a:2b:3c:4d:5e 001a.2b3c.4d5e 10.0.0.1:22 https://10.0.0.5/admin, /var/log/syslog");
        Assert.Contains(("fe80::1/64", "ipv6"), f);
        Assert.Contains(("2001:db8::/32", "ipv6"), f);
        Assert.Contains(("00:1a:2b:3c:4d:5e", "mac"), f);
        Assert.Contains(("001a.2b3c.4d5e", "mac"), f);
        Assert.Contains(("10.0.0.1:22", "ipv4"), f);
        Assert.Contains(("https://10.0.0.5/admin", "url"), f);
        Assert.Contains(("/var/log/syslog", "path"), f);
    }

    [Fact]
    public void Leaves_look_alikes_alone()
    {
        var f = Found("version 1.2.3 and 10.0.0.256 and std::string a::b and stderr and setup");
        Assert.DoesNotContain(f, x => x.Rule is "ipv4" or "ipv6" or "number" or "error" or "up");
    }

    [Fact]
    public void Log_levels_are_case_sensitive()
    {
        var f = Found("INFO more info DEBUG");
        Assert.Contains(("INFO", "info"), f);
        Assert.Contains(("DEBUG", "debug"), f);
        Assert.DoesNotContain(("info", "info"), f);
    }
}
