using RemoteMan.Core.Model;

namespace RemoteMan.Core.Discovery;

/// <summary>How a port is checked once it's open.</summary>
public enum ProbeKind
{
    /// <summary>Server speaks first: "SSH-2.0-…".</summary>
    Ssh,
    /// <summary>X.224 connection request with RDP negotiation; the TLS certificate names the computer.</summary>
    Rdp,
    /// <summary>TLS, then GET / (page title, server header, certificate names).</summary>
    Https,
    /// <summary>Plain GET /.</summary>
    Http,
    /// <summary>Server speaks first: "RFB 003.008".</summary>
    Vnc,
    /// <summary>Server speaks first (options or a login prompt), or waits.</summary>
    Telnet,
    /// <summary>WinRM: POST /wsman answers 401/405 with Microsoft-HTTPAPI.</summary>
    WinRm,
    /// <summary>MikroTik WinBox: an open port is all there is to see.</summary>
    Open,
    /// <summary>A port you added: whatever answers (SSH banner, TLS, HTTP, RDP) decides.</summary>
    Auto,
}

/// <summary>One kind of service a scan looks for.</summary>
public sealed record ScanService(string Id, string Label, int Port, EntryKind Kind, ProbeKind Probe, bool OnByDefault)
{
    public static IReadOnlyList<ScanService> Catalog { get; } =
    [
        new("ssh", "SSH", 22, EntryKind.Ssh, ProbeKind.Ssh, true),
        new("rdp", "RDP", 3389, EntryKind.Rdp, ProbeKind.Rdp, true),
        new("https", "HTTPS", 443, EntryKind.Web, ProbeKind.Https, true),
        new("http", "HTTP", 80, EntryKind.Web, ProbeKind.Http, true),
        new("https-alt", "HTTPS 8443", 8443, EntryKind.Web, ProbeKind.Https, false),
        new("http-alt", "HTTP 8080", 8080, EntryKind.Web, ProbeKind.Http, false),
        new("proxmox", "Proxmox 8006", 8006, EntryKind.Web, ProbeKind.Https, false),
        new("vnc", "VNC", 5900, EntryKind.Vnc, ProbeKind.Vnc, false),
        new("telnet", "Telnet", 23, EntryKind.Telnet, ProbeKind.Telnet, false),
        new("winrm", "WinRM", 5985, EntryKind.PowerShell, ProbeKind.WinRm, false),
        new("winbox", "WinBox", 8291, EntryKind.WinBox, ProbeKind.Open, false),
    ];

    public static ScanService? Find(string id) => Catalog.FirstOrDefault(s => s.Id == id);

    /// <summary>A port typed under "Other ports": identified by what answers.</summary>
    public static ScanService Custom(int port) => new($"port-{port}", $"Port {port}", port, EntryKind.Web, ProbeKind.Auto, false);

    /// <summary>"8081, 9443 10000" to ports; junk is skipped.</summary>
    public static IReadOnlyList<int> ParsePorts(string? text) =>
        (text ?? "").Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => int.TryParse(p, out var n) ? n : 0).Where(n => n is > 0 and < 65536).Distinct().ToList();
}

/// <summary>Where a name for a device came from. Lower values are trusted more.</summary>
public enum NameSource
{
    /// <summary>Asked the device itself after logging in over SSH.</summary>
    Login = 0,
    /// <summary>Reverse DNS (PTR), confirmed by a forward lookup back to the same address.</summary>
    DnsConfirmed = 1,
    /// <summary>The RDP certificate (a Windows computer's own FQDN).</summary>
    RdpCertificate = 2,
    /// <summary>NetBIOS name query (Windows, Samba, many NAS boxes).</summary>
    NetBios = 3,
    /// <summary>Reverse DNS (PTR) without a matching forward lookup.</summary>
    Dns = 4,
    /// <summary>A web server's certificate (not a wildcard or a vendor default).</summary>
    WebCertificate = 5,
    /// <summary>Host name typed into the range.</summary>
    Typed = 6,
}

public sealed record NameHint(string Name, NameSource Source)
{
    public string SourceText => Source switch
    {
        NameSource.Login => "asked the device",
        NameSource.DnsConfirmed => "DNS",
        NameSource.Dns => "reverse DNS",
        NameSource.RdpCertificate => "RDP certificate",
        NameSource.NetBios => "NetBIOS",
        NameSource.WebCertificate => "web certificate",
        _ => "typed",
    };
}

/// <summary>An open port and what's behind it.</summary>
public sealed class ServiceFinding
{
    public required ScanService Service { get; init; }
    public int Port => Service.Port;
    /// <summary>The entry kind to make: the service's, or what a custom port turned out to be.</summary>
    public EntryKind Kind { get; set; }
    /// <summary>The protocol answered as expected (an SSH banner, an RDP negotiation reply, an HTTP response…).
    /// Unconfirmed ports are open but said nothing recognisable: a firewall that accepts everything, or something else.</summary>
    public bool Confirmed { get; set; }
    /// <summary>Web: the scheme that worked.</summary>
    public bool Tls { get; set; }
    /// <summary>"OpenSSH 9.6p1 Ubuntu", "nginx", page title…</summary>
    public string? Product { get; set; }
    /// <summary>Web: the page title.</summary>
    public string? Title { get; set; }
    /// <summary>RDP: the server requires Network Level Authentication.</summary>
    public bool Nla { get; set; }
    /// <summary>A credential that logged in (checked by the device itself).</summary>
    public Guid? CredentialId { get; set; }
    /// <summary>What happened with the logins tried, for the row's tooltip.</summary>
    public string? LoginNote { get; set; }
    /// <summary>Web: the site asks for a login with the browser's pop-up (HTTP basic).</summary>
    public bool BasicAuth { get; set; }
    /// <summary>Plain HTTP that only sends you to the HTTPS port also found: not worth an entry of its own.</summary>
    public bool RedirectsToHttps { get; set; }

    public string Tag => Kind switch
    {
        EntryKind.Ssh => "SSH", EntryKind.Rdp => "RDP", EntryKind.Vnc => "VNC", EntryKind.Telnet => "TEL",
        EntryKind.PowerShell => "PS", EntryKind.WinBox => "WBX", _ => "WEB",
    };

    public string Url
    {
        get
        {
            var scheme = Tls ? "https" : "http";
            var dflt = Tls ? 443 : 80;
            return Port == dflt ? $"{scheme}://{{host}}/" : $"{scheme}://{{host}}:{Port}/";
        }
    }
}

/// <summary>One address that answered.</summary>
public sealed class ScanHost
{
    public required string Address { get; init; }
    /// <summary>The subnet (as typed) it was found in.</summary>
    public string? Range { get; init; }
    /// <summary>Gateway site it was reached through; null = directly from this PC.</summary>
    public string? Site { get; init; }
    public List<ServiceFinding> Services { get; } = new();
    public List<NameHint> Names { get; } = new();
    /// <summary>Icon key for a vendor or OS (VendorMarks), when recognised.</summary>
    public string? Vendor { get; set; }
    /// <summary>"Debian 12", "FortiGate", "Windows Server"…</summary>
    public string? Os { get; set; }
    /// <summary>MAC address, when the device is on this PC's own network (for Wake-on-LAN).</summary>
    public string? Mac { get; set; }

    /// <summary>The best name: the most trusted source, short names and IPs last.</summary>
    public NameHint? BestName => Names
        .Where(n => !string.IsNullOrWhiteSpace(n.Name))
        .OrderBy(n => n.Source)
        .FirstOrDefault();

    public void AddName(string? name, NameSource source)
    {
        var clean = HostNames.Clean(name);
        if (clean is null || System.Net.IPAddress.TryParse(clean, out _)) return;
        lock (Names)
        {
            if (Names.Any(n => string.Equals(n.Name, clean, StringComparison.OrdinalIgnoreCase) && n.Source <= source)) return;
            Names.RemoveAll(n => string.Equals(n.Name, clean, StringComparison.OrdinalIgnoreCase));
            Names.Add(new NameHint(clean, source));
        }
    }
}

/// <summary>A credential to try, already decrypted for the scan (it never leaves this PC).</summary>
public sealed record ScanCredential(Guid Id, string Name, string? UserName, string? Domain, string? Password, string? PrivateKey, string? Passphrase)
{
    public bool HasPassword => !string.IsNullOrEmpty(Password);
    public bool HasKey => !string.IsNullOrEmpty(PrivateKey);
    public string Display => Domain is { Length: > 0 } d ? $"{d}\\{UserName}" : UserName ?? "";
}

/// <summary>Result of trying one login.</summary>
public enum LoginOutcome { Accepted, Rejected, NotTried, Failed }

public sealed record LoginAttempt(LoginOutcome Outcome, string? HostName = null, string? Os = null, string? Note = null);
