using System.Net;
using System.Text.RegularExpressions;

namespace RemoteMan.Core.Discovery;

public static class HostNames
{
    /// <summary>Names that say nothing about the device (defaults, placeholders).</summary>
    private static readonly HashSet<string> Meaningless = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", "localhost.localdomain", "localdomain", "local", "unknown", "none", "default", "(none)",
        "ip6-localhost", "router", "gateway", "device", "server", "host", "example.com", "www", "test",
    };

    /// <summary>A usable host name, or null: trimmed, no trailing dot, no wildcard, no spaces, not a placeholder.</summary>
    public static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim().TrimEnd('.');
        if (n.StartsWith("*.", StringComparison.Ordinal)) return null;
        if (n.Length is 0 or > 253) return null;
        if (!Regex.IsMatch(n, @"^[A-Za-z0-9_]([A-Za-z0-9_\-]{0,62})(\.[A-Za-z0-9_]([A-Za-z0-9_\-]{0,62}))*$")) return null;
        if (Meaningless.Contains(n)) return null;
        // A reverse-DNS name that is just the address written out (10-0-0-5.isp.net, ip-10-0-0-5.ec2.internal) is no name.
        if (Regex.IsMatch(n, @"(^|[.\-])(ip-?)?\d{1,3}[\-.]\d{1,3}[\-.]\d{1,3}[\-.]\d{1,3}([.\-]|$)", RegexOptions.IgnoreCase)) return null;
        return n;
    }

    /// <summary>"dc01.corp.local" → "dc01".</summary>
    public static string Short(string name)
    {
        if (IPAddress.TryParse(name, out _)) return name;
        var i = name.IndexOf('.');
        return i > 0 ? name[..i] : name;
    }
}

/// <summary>What an SSH banner, a web page or a certificate says about the device: vendor and OS.</summary>
public static class Fingerprint
{
    public sealed record Guess(string? Vendor, string? Os, string? Product);

    /// <summary>"SSH-2.0-OpenSSH_9.2p1 Debian-2+deb12u3" → OpenSSH 9.2p1, Debian 12.</summary>
    public static Guess FromSshBanner(string banner)
    {
        var b = banner.Trim();
        var soft = b.StartsWith("SSH-", StringComparison.Ordinal) && b.IndexOf('-', 4) is > 0 and var dash ? b[(dash + 1)..] : b;
        string? product = soft;
        var m = Regex.Match(soft, @"^OpenSSH_([\w.]+)(?:\s+(.*))?$");
        if (m.Success) product = $"OpenSSH {m.Groups[1].Value}";

        if (Regex.IsMatch(soft, @"OpenSSH_for_Windows", RegexOptions.IgnoreCase)) return new("windows", "Windows", product);
        if (Regex.IsMatch(soft, @"Ubuntu", RegexOptions.IgnoreCase)) return new("ubuntu", UbuntuRelease(soft), product);
        if (Regex.IsMatch(soft, @"Debian", RegexOptions.IgnoreCase)) return new("debian", DebianRelease(soft), product);
        if (Regex.IsMatch(soft, @"Raspbian", RegexOptions.IgnoreCase)) return new("debian", "Raspberry Pi OS", product);
        if (Regex.IsMatch(soft, @"^ROSSSH", RegexOptions.IgnoreCase)) return new("mikrotik", "MikroTik RouterOS", "RouterOS SSH");
        if (Regex.IsMatch(soft, @"^Cisco", RegexOptions.IgnoreCase)) return new("cisco", "Cisco", product);
        if (Regex.IsMatch(soft, @"^FortiSSH|Fortinet", RegexOptions.IgnoreCase)) return new("fortigate", "FortiOS", product);
        if (Regex.IsMatch(soft, @"FreeBSD", RegexOptions.IgnoreCase)) return new(null, "FreeBSD", product);
        if (Regex.IsMatch(soft, @"^dropbear", RegexOptions.IgnoreCase)) return new("linux", "Embedded Linux", product?.Replace('_', ' '));
        if (Regex.IsMatch(soft, @"^(HUAWEI|Comware|HPE?)", RegexOptions.IgnoreCase)) return new(null, null, product);
        if (Regex.IsMatch(soft, @"^(RomSShell|Allegro)", RegexOptions.IgnoreCase)) return new(null, "Embedded device", product);
        if (m.Success && m.Groups[2].Value.Length == 0) return new("linux", null, product);   // plain OpenSSH: some Unix
        return new(null, null, product);
    }

    private static string DebianRelease(string s)
    {
        var m = Regex.Match(s, @"deb(\d+)u", RegexOptions.IgnoreCase);
        return m.Success ? $"Debian {m.Groups[1].Value}" : "Debian";
    }

    private static string UbuntuRelease(string s)
    {
        // The OpenSSH version pins the release closely enough.
        var v = Regex.Match(s, @"OpenSSH_(\d+\.\d+)").Groups[1].Value;
        return v switch
        {
            "8.2" => "Ubuntu 20.04", "8.9" => "Ubuntu 22.04", "9.6" => "Ubuntu 24.04", "9.7" => "Ubuntu 24.10",
            "9.9" => "Ubuntu 25.04", "10.0" => "Ubuntu 25.10", _ => "Ubuntu",
        };
    }

    private static readonly (string Pattern, string Vendor, string Os)[] WebMarks =
    [
        (@"FortiGate|Fortinet|FortiOS", "fortigate", "FortiGate"),
        (@"Proxmox Virtual Environment|pve-api-daemon|Proxmox", "proxmox", "Proxmox VE"),
        (@"Proxmox Backup", "proxmox", "Proxmox Backup Server"),
        (@"RouterOS|MikroTik|mikrotik", "mikrotik", "MikroTik RouterOS"),
        (@"TrueNAS|FreeNAS", "truenas", "TrueNAS"),
        (@"OPNsense", "opnsense", "OPNsense"),
        (@"pfSense", "opnsense", "pfSense"),
        (@"UniFi|Ubiquiti", "unifi", "UniFi"),
        (@"Pi-hole", "pihole", "Pi-hole"),
        (@"Home Assistant", "homeassistant", "Home Assistant"),
        (@"Portainer", "portainer", "Portainer"),
        (@"Grafana", "grafana", "Grafana"),
        (@"Zabbix", "zabbix", "Zabbix"),
        (@"Nextcloud", "nextcloud", "Nextcloud"),
        (@"GitLab", "gitlab", "GitLab"),
        (@"Uptime Kuma", "uptimekuma", "Uptime Kuma"),
        (@"Jellyfin", "jellyfin", "Jellyfin"),
        (@"Plex", "plex", "Plex"),
        (@"Traefik", "traefik", "Traefik"),
        (@"Bitwarden|Vaultwarden", "bitwarden", "Vaultwarden"),
        (@"Synology|DiskStation", "", "Synology DSM"),
        (@"QNAP|QTS", "", "QNAP"),
        (@"iDRAC|Integrated Dell Remote Access", "", "Dell iDRAC"),
        (@"\biLO\b|Integrated Lights-Out", "", "HPE iLO"),
        (@"VMware ESXi|ESXi", "", "VMware ESXi"),
        (@"vCenter|vSphere", "", "VMware vCenter"),
        (@"Cisco", "cisco", "Cisco"),
        (@"Aruba", "aruba", "Aruba"),
        (@"Microsoft-IIS", "windows", "Windows (IIS)"),
    ];

    /// <summary>What a page's title, server header or certificate says about the device.</summary>
    public static Guess FromWeb(string? title, string? server, string? certificateText = null)
    {
        var text = string.Join(" | ", new[] { title, server, certificateText }.Where(t => !string.IsNullOrEmpty(t)));
        foreach (var (pattern, vendor, os) in WebMarks)
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
                return new(vendor.Length > 0 ? vendor : null, os, null);
        return new(null, null, null);
    }

    /// <summary>The page's &lt;title&gt;, cleaned up (entities, white space), or null.</summary>
    public static string? HtmlTitle(string html)
    {
        var m = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!m.Success) return null;
        var t = WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"\s+", " ")).Trim();
        return t.Length == 0 ? null : t.Length > 120 ? t[..120] : t;
    }

    /// <summary>A name inside a page title that names the device ("pve1 - Proxmox Virtual Environment", "RouterOS router configuration page" has none).</summary>
    public static string? NameFromTitle(string? title)
    {
        if (title is null) return null;
        var m = Regex.Match(title, @"^([A-Za-z0-9][A-Za-z0-9.\-]*)\s+-\s+Proxmox", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value;
        m = Regex.Match(title, @"^([A-Za-z0-9][A-Za-z0-9.\-]*)\s+-\s+(TrueNAS|OPNsense|pfSense)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }
}
