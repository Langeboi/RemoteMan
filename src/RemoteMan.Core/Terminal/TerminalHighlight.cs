using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RemoteMan.Core.Terminal;

/// <summary>One kind of text that terminal highlighting colours, such as errors or IP addresses.</summary>
/// <param name="Id">Stable key, saved in terminal.json.</param>
/// <param name="Pattern">Regular expression in the syntax shared by .NET and JavaScript, without capturing groups
/// (use <c>(?:...)</c>): the terminal page joins every rule into one expression and tells them apart by group number.</param>
/// <param name="CaseSensitive">Matched as written (INFO, not info), otherwise case is ignored.</param>
/// <param name="Sgr">The colour as ANSI SGR parameters, so it follows the terminal theme's palette ("91" = bright red).</param>
/// <param name="Preview">The colour in the default RemoteMan terminal theme, for the preview in the Theme window.</param>
public sealed record HighlightRule(string Id, string Name, string Example, string Pattern, bool CaseSensitive, string Sgr, string Preview)
{
    public bool Bold => Sgr.Split(';').Contains("1");
    public bool Underline => Sgr.Split(';').Contains("4");
}

/// <summary>A named set of rules, picked in More > Theme or the terminal's look menu. <paramref name="Rules"/> names
/// rules from <see cref="TerminalHighlight.Rules"/>; a preset with <paramref name="OwnRules"/> (the MobaXterm ones)
/// brings its own keyword lists and colours instead, all on to start with.</summary>
public sealed record HighlightPreset(string Name, string Description, string[] Rules, HighlightRule[]? OwnRules = null)
{
    /// <summary>The rules this preset can switch on, in priority order.</summary>
    public IReadOnlyList<HighlightRule> Available => OwnRules ?? TerminalHighlight.Rules;

    public IEnumerable<string> OnByDefault => OwnRules?.Select(r => r.Id) ?? Rules;
}

/// <summary>
/// Terminal text highlighting, like MobaXterm's: errors red, warnings yellow, IPs, MACs, URLs, paths, dates and
/// network-gear words coloured as the output arrives. The rules live here; the terminal page (Assets/terminal)
/// applies them to the output stream, and <see cref="Spans"/> does the same for the preview and the tests.
/// Only text in the terminal's default colour is touched, and full-screen programs (vim, htop) are left alone.
/// </summary>
public static class TerminalHighlight
{
    private const string Hex4 = "[0-9a-f]{1,4}";

    public static readonly HighlightRule[] Rules =
    [
        new("url", "Web addresses", "https://10.0.0.5/admin",
            @"\b(?:https?|ftps?|sftp|ssh|wss?|file)://[^\s""'<>`]*[^\s""'<>`.,;:!?)\]}]", false, "4;94", "#6CB6FF"),
        new("mac", "MAC addresses", "00:1a:2b:3c:4d:5e, 001a.2b3c.4d5e",
            @"(?<![\w:.-])(?:[0-9a-f]{2}(?::[0-9a-f]{2}){5}|[0-9a-f]{2}(?:-[0-9a-f]{2}){5}|[0-9a-f]{4}\.[0-9a-f]{4}\.[0-9a-f]{4})(?![\w:.-])", false, "95", "#DE96FF"),
        new("ipv4", "IPv4 addresses", "192.168.1.10/24, 10.0.0.1:22",
            @"(?<![\w.])(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:/\d{1,2}|:\d{1,5})?(?!\w|\.\d)", false, "96", "#5FE3EE"),
        new("ipv6", "IPv6 addresses", "fe80::1, 2001:db8::/32",
            $@"(?<![\w:.])(?=[0-9a-f:]*\d)(?:(?:{Hex4}:){{7}}{Hex4}|{Hex4}(?::{Hex4}){{0,6}}::(?:{Hex4}(?::{Hex4}){{0,5}})?|::{Hex4}(?::{Hex4}){{0,6}})(?:/\d{{1,3}})?(?![\w:])", false, "96", "#5FE3EE"),
        new("datetime", "Dates and times", "2026-12-09 10:48:01, Dec  9 10:48:01",
            @"(?<![\w:.-])(?:\d{4}[-/]\d{2}[-/]\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:[.,]\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?|(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec) {1,2}\d{1,2}(?: \d{4})? \d{2}:\d{2}:\d{2}(?:\.\d+)?|\d{1,2}:\d{2}:\d{2}(?:[.,]\d+)?)(?![\w:])", false, "35", "#C873F0"),
        new("down", "Link down states", "down, administratively down, err-disabled, notconnect",
            @"\b(?:administratively down|down|err-?disabled|errdisable|notconnect|not connected|disconnected|blocking|inactive|suspended|shutdown|disabled|offline|discarding|lost)\b", false, "91", "#FF7A80"),
        new("up", "Link up states", "up, connected, forwarding, full, established",
            @"\b(?:up|connected|forwarding|full|established|learning|bundled)\b", false, "92", "#7AE582"),
        new("error", "Errors and failures", "error, failed, denied, refused, timed out",
            @"\b(?:errors?|err|fail(?:s|ed|ure|ures)?|fatal|critical|crit|emerg(?:ency)?|denied|refused|unreachable|panic|exception|abort(?:ed)?|timed? ?out|invalid|corrupt(?:ed)?|segfault|killed|not found|no such file or directory|could not|cannot|can't|unable to)\b", false, "1;91", "#FF7A80"),
        new("warning", "Warnings", "warning, deprecated, retrying, unknown",
            @"\b(?:warn(?:ing)?s?|deprecated|caution|retry(?:ing)?|degraded|unknown|skipp(?:ed|ing)|missing|expired?|not responding)\b", false, "93", "#FFE06B"),
        new("success", "Success", "ok, success, passed, done, running, active",
            @"\[ *ok *\]|\b(?:ok|okay|success(?:ful(?:ly)?)?|succeeded|passed|done|completed?|enabled|active|running|online|healthy|accepted|authenticated|ready|started)\b", false, "92", "#7AE582"),
        new("interface", "Interface names", "Gi1/0/24, Te1/1/1, Port-channel1, Vlan10, eth0, ens18",
            @"\b(?:(?:Hundred|Forty|Twenty[Ff]ive|Ten)?Gig(?:abit)?E(?:thernet)?|FastEthernet|Ethernet|Port-channel|Vlan|Loopback|Tunnel|Management|Serial|Bundle-Ether|Hu|Fo|Twe|Te|Gi|Fa|Eth|Et|Po|Vl|Lo|Tu|Mgmt|Se|xe-|ge-|et-|ae|irb|fxp|em|eth|eno|ens|enp\d+s|wlan|bond|br|vmbr|veth|tap|tun|wg)\d+(?:[/:.]\d+)*\b", false, "36", "#2BC8D6"),
        new("info", "INFO and NOTICE", "INFO, NOTICE",
            @"\b(?:INFO|NOTICE)\b", true, "94", "#6CB6FF"),
        new("debug", "DEBUG and TRACE", "DEBUG, TRACE, VERBOSE",
            @"\b(?:DEBUG|TRACE|VERBOSE)\b", true, "90", "#6E7680"),
        new("path", "File paths", "/var/log/syslog, ~/.ssh/config, C:\\Windows",
            @"(?<![\w/~.-])(?:~|\.{1,2})?(?:/[\w.@%+~-]+)+/?|\b[a-z]:\\(?:[^\\\s:*?""<>|]+\\?)*", false, "34", "#3B9CFF"),
        new("number", "Numbers", "42, 3.14, 0x1f, 250ms, 98%",
            @"(?<![\w.:/-])(?:0x[0-9a-f]+|\d+(?:\.\d+)?(?:%|ms|[kmgt]i?b)?)(?![\w.:/])", false, "33", "#E8C547"),
    ];

    // MobaXterm's built-in syntax profiles, as close as its keyword lists and colours go. Plain ANSI colours,
    // like MobaXterm, so they follow the terminal theme.
    private const string Ipv4 = @"(?<![\w.])(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:/\d{1,2})?(?!\w|\.\d)";

    private static readonly HighlightRule[] MobaStandard =
    [
        new("moba-url", "Web addresses (underlined)", "https://10.0.0.5/admin",
            @"\b(?:https?|ftps?|sftp|ssh|file)://[^\s""'<>`]*[^\s""'<>`.,;:!?)\]}]", false, "4", "#DDE1E6"),
        new("moba-address", "Addresses, localhost, null, none", "192.168.1.10, localhost, null",
            Ipv4 + @"|\b(?:localhost|null|none|nil|undefined)\b", false, "35", "#C873F0"),
        new("moba-error", "Errors (red)", "error, failed, denied, invalid, corrupt",
            @"\b(?:errors?|fail(?:s|ed|ure)?|fatal|denied|invalid|corrupt(?:ed)?|refused|rejected|unreachable|abort(?:ed)?|critical|crit|exception|illegal|bad|wrong|killed|timed? ?out|panic|segfault)\b", false, "31", "#F0525A"),
        new("moba-warning", "Warnings (yellow)", "warning, not found, deprecated, could not",
            @"\b(?:warn(?:ing)?s?|not found|deprecated|unexpected|could not|cannot|can't|unable to|unknown|missing|ignored|skipped|retry(?:ing)?|expired)\b", false, "33", "#E8C547"),
        new("moba-ok", "OK words (green)", "ok, enabled, connected, successful",
            @"\b(?:ok|okay|enabled|connected|success(?:ful(?:ly)?)?|succeeded|passed|done|accepted|established|active|running|online|true|yes)\b", false, "32", "#4EC95A"),
        new("moba-info", "Info words (cyan)", "info, note, loading, starting",
            @"\b(?:info|information|note|notice|loading|starting|started|stopping|stopped|reading|writing|waiting|debug)\b", false, "36", "#2BC8D6"),
    ];

    private static readonly HighlightRule[] MobaCisco =
    [
        new("moba-comment", "! lines (blue)", "! interface config",
            @"(?<=^|[\r\n])![^\r\n]*", false, "34", "#3B9CFF"),
        new("moba-down", "Down states (red)", "down, shutdown, disabled, err-disabled",
            @"\b(?:administratively down|down|shutdown|disabled|err-?disabled|errdisable|notconnect|errors?|fail(?:ed|ure)?|deny|denied|blocking|inactive|invalid)\b", false, "31", "#F0525A"),
        new("moba-up", "Up states (green)", "up, enabled, connected, ok",
            @"\b(?:up|enabled|connected|ok|permit|forwarding|full|established|active)\b", false, "32", "#4EC95A"),
        new("moba-names", "Interfaces, VLANs, MACs (yellow)", "Gi1/0/24, Vlan10, 001a.2b3c.4d5e, localhost",
            @"(?<![\w:.-])(?:[0-9a-f]{4}\.[0-9a-f]{4}\.[0-9a-f]{4}|[0-9a-f]{2}(?::[0-9a-f]{2}){5}|[0-9a-f]{2}(?:-[0-9a-f]{2}){5})(?![\w:.-])|\blocalhost\b|\b(?:(?:Hundred|Forty|Twenty[Ff]ive|Ten)?Gig(?:abit)?E(?:thernet)?|FastEthernet|Ethernet|Port-channel|Vlan|Loopback|Tunnel|Serial|Dialer|BVI|Hu|Fo|Twe|Te|Gi|Fa|Eth|Et|Po|Vl|Lo|Tu|Se|Mgmt)\d+(?:[/:.]\d+)*\b", false, "33", "#E8C547"),
        new("moba-config", "Config keywords (magenta)", "interface, switchport, logging, hostname",
            @"\b(?:interface|class|class-map|policy-map|logging|switchport|hostname|router|vlan|access-list|description|line|banner|snmp-server|ntp|aaa|username|enable|service|spanning-tree|crypto|network|neighbor|channel-group|trunk|access|mode|native|allowed)\b", false, "35", "#C873F0"),
        new("moba-command", "Commands (cyan)", "show, ip address, speed, duplex",
            @"\b(?:show|route|ip address|ip route|speed|duplex|mtu|bandwidth|encapsulation|no|write|copy|ping|traceroute|configure|terminal|end|exit)\b", false, "36", "#2BC8D6"),
    ];

    public static readonly HighlightPreset[] Presets =
    [
        new("Off", "No highlighting: output appears exactly as the server sends it.", []),
        new("Standard", "Errors, warnings and success words, addresses, URLs, paths and dates.",
            ["url", "mac", "ipv4", "ipv6", "datetime", "error", "warning", "success", "path"]),
        new("Network devices", "For switches, routers and firewalls: interface names, up and down states, addresses and errors.",
            ["url", "mac", "ipv4", "ipv6", "datetime", "error", "warning", "down", "up", "interface", "number"]),
        new("Logs", "For tail -f and journalctl: log levels, timestamps, errors, warnings, addresses and numbers.",
            ["url", "ipv4", "ipv6", "datetime", "error", "warning", "success", "info", "debug", "path", "number"]),
        new("Everything", "Every rule at once.", Rules.Select(r => r.Id).ToArray()),
        new("MobaXterm", "MobaXterm's \"Standard keywords\" look: errors red, OK words green, warnings yellow, addresses magenta, info words cyan, URLs underlined.",
            [], MobaStandard),
        new("MobaXterm Cisco", "MobaXterm's \"Cisco\" look: down states red, up states green, interfaces and MACs yellow, config words magenta, commands cyan, ! lines blue.",
            [], MobaCisco),
    ];

    /// <summary>New installs start without highlighting: output looks exactly as before until a preset is picked.</summary>
    public const string DefaultPreset = "Off";

    public static HighlightPreset FindPreset(string? name) =>
        Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) ?? Presets.First(p => p.Name == DefaultPreset);

    /// <summary>The rules that are on: the preset's, with the user's own per-rule switches on top. In display order.</summary>
    public static IReadOnlyList<HighlightRule> Enabled(string? preset, IReadOnlyDictionary<string, bool>? overrides = null)
    {
        var p = FindPreset(preset);
        var on = p.OnByDefault.ToHashSet();
        if (overrides is not null)
            foreach (var (id, value) in overrides)
                if (value) on.Add(id); else on.Remove(id);
        return p.Available.Where(r => on.Contains(r.Id)).ToList();
    }

    /// <summary>What the terminal page needs: one object per rule, in priority order.</summary>
    public static JsonArray ToJson(IEnumerable<HighlightRule> rules)
    {
        var a = new JsonArray();
        foreach (var r in rules)
            a.Add(new JsonObject { ["p"] = r.Pattern, ["cs"] = r.CaseSensitive, ["sgr"] = r.Sgr });
        return a;
    }

    /// <summary>Where the rules colour a line of plain text: the same leftmost-first, earlier-rule-wins matching the terminal page does.</summary>
    public static List<(int Start, int Length, HighlightRule Rule)> Spans(string text, IReadOnlyList<HighlightRule> rules)
    {
        var result = new List<(int, int, HighlightRule)>();
        if (rules.Count == 0 || text.Length == 0) return result;
        var ci = rules.Where(r => !r.CaseSensitive).ToList();
        var cs = rules.Where(r => r.CaseSensitive).ToList();
        var matchers = new List<(Regex Re, List<HighlightRule> Rules)>();
        if (ci.Count > 0) matchers.Add((Combine(ci, RegexOptions.IgnoreCase), ci));
        if (cs.Count > 0) matchers.Add((Combine(cs, RegexOptions.None), cs));

        var pos = 0;
        while (pos < text.Length)
        {
            Match? best = null; HighlightRule? bestRule = null;
            foreach (var (re, list) in matchers)
            {
                var m = re.Match(text, pos);
                while (m.Success && m.Length == 0) m = m.NextMatch();
                if (!m.Success) continue;
                if (best is null || m.Index < best.Index || m.Index == best.Index && Order(rules, Owner(m, list)) < Order(rules, bestRule!))
                { best = m; bestRule = Owner(m, list); }
            }
            if (best is null) break;
            result.Add((best.Index, best.Length, bestRule!));
            pos = best.Index + best.Length;
        }
        return result;
    }

    private static int Order(IReadOnlyList<HighlightRule> rules, HighlightRule r)
    {
        for (var i = 0; i < rules.Count; i++) if (ReferenceEquals(rules[i], r)) return i;
        return int.MaxValue;
    }

    private static HighlightRule Owner(Match m, List<HighlightRule> rules)
    {
        for (var g = 1; g < m.Groups.Count; g++) if (m.Groups[g].Success) return rules[g - 1];
        return rules[0];
    }

    private static Regex Combine(IEnumerable<HighlightRule> rules, RegexOptions options) =>
        new(string.Join("|", rules.Select(r => "(" + r.Pattern + ")")), options | RegexOptions.CultureInvariant);
}
