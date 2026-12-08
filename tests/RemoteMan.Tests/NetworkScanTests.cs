using System.Net;
using System.Net.Sockets;
using System.Text;
using RemoteMan.Core.Discovery;
using RemoteMan.Core.Model;
using Xunit;

namespace RemoteMan.Tests;

public class NetworkScanTests
{
    // ── ranges ──────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Subnet_LeavesOutNetworkAndBroadcast()
    {
        var p = ScanRange.Parse("10.0.10.0/24");
        Assert.True(p.Ok);
        Assert.Equal(254, p.Hosts.Count);
        Assert.Equal("10.0.10.1", p.Hosts[0]);
        Assert.Equal("10.0.10.254", p.Hosts[^1]);
        Assert.Equal(2, ScanRange.Parse("10.0.0.4/31").Hosts.Count);
        Assert.Single(ScanRange.Parse("10.0.0.4/32").Hosts);
        // A host address with a prefix still means the whole subnet.
        Assert.Equal("10.0.10.1", ScanRange.Parse("10.0.10.77/24").Hosts[0]);
    }

    [Fact]
    public void Ranges_ListsAndNames()
    {
        Assert.Equal(6, ScanRange.Parse("10.0.0.20-25").Hosts.Count);
        Assert.Equal(9, ScanRange.Parse("10.0.0.250-10.0.1.2").Hosts.Count);
        var mixed = ScanRange.Parse("10.0.0.1, 10.0.0.2\n10.0.0.1  nas.lab.local");
        Assert.Equal(["10.0.0.1", "10.0.0.2", "nas.lab.local"], mixed.Hosts);
    }

    [Fact]
    public void Ranges_RefusesJunkAndHugeSubnets()
    {
        Assert.False(ScanRange.Parse("10.0.0.0/16").Ok);
        Assert.False(ScanRange.Parse("10.0.0.30-20").Ok);
        Assert.False(ScanRange.Parse("not a host!").Ok);
        Assert.Equal(4094, ScanRange.Parse("10.0.0.0/20").Hosts.Count);
    }

    [Fact]
    public void Hosts_SortNumerically()
    {
        var list = new List<string> { "10.0.0.10", "nas", "10.0.0.2", "9.1.1.1" };
        list.Sort(ScanRange.CompareHosts);
        Assert.Equal(["9.1.1.1", "10.0.0.2", "10.0.0.10", "nas"], list);
    }

    // ── fingerprints and names ──────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.2p1 Debian-2+deb12u3", "debian", "Debian 12")]
    [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13.5", "ubuntu", "Ubuntu 24.04")]
    [InlineData("SSH-2.0-ROSSSH", "mikrotik", "MikroTik RouterOS")]
    [InlineData("SSH-2.0-OpenSSH_for_Windows_9.5", "windows", "Windows")]
    [InlineData("SSH-2.0-Cisco-1.25", "cisco", "Cisco")]
    public void SshBanner_NamesTheSystem(string banner, string vendor, string os)
    {
        var g = Fingerprint.FromSshBanner(banner);
        Assert.Equal(vendor, g.Vendor);
        Assert.Equal(os, g.Os);
    }

    [Fact]
    public void WebPages_NameTheProduct()
    {
        Assert.Equal("proxmox", Fingerprint.FromWeb("pve1 - Proxmox Virtual Environment", null).Vendor);
        Assert.Equal("fortigate", Fingerprint.FromWeb(null, null, "CN=FGT60FTK1234, O=Fortinet").Vendor);
        Assert.Equal("Synology DSM", Fingerprint.FromWeb("Synology DiskStation - nas01", "nginx").Os);
        Assert.Equal("pve1", Fingerprint.NameFromTitle("pve1 - Proxmox Virtual Environment"));
        Assert.Equal("Login & stuff", Fingerprint.HtmlTitle("<html><head><TITLE>\n Login &amp; stuff </TITLE>"));
    }

    [Theory]
    [InlineData("dc01.corp.local", "dc01.corp.local")]
    [InlineData("localhost", null)]
    [InlineData("*.lab.local", null)]
    [InlineData("10-0-0-5.isp.example.net", null)]
    [InlineData("ip-10-0-0-5.ec2.internal", null)]
    [InlineData("pve1.", "pve1")]
    [InlineData("has space", null)]
    public void HostNames_AreCleaned(string name, string? expected) => Assert.Equal(expected, HostNames.Clean(name));

    [Fact]
    public void BestName_PrefersWhatTheDeviceSaid()
    {
        var h = new ScanHost { Address = "10.0.0.5" };
        h.AddName("pve1.lab.local", NameSource.WebCertificate);
        h.AddName("10-0-0-5.dhcp.lan", NameSource.Dns);    // address written out: dropped
        h.AddName("PVE1", NameSource.NetBios);
        Assert.Equal(NameSource.NetBios, h.BestName!.Source);
        h.AddName("pve1", NameSource.Login);
        Assert.Equal("pve1", h.BestName!.Name);
        Assert.Equal("pve1", ScanImport.DefaultName(h));
    }

    // ── wire formats ────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void RdpConfirm_IsParsed()
    {
        byte[] nla = [0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0, 0, 0x12, 0x34, 0x00, 0x02, 0x1F, 0x08, 0x00, 0x02, 0x00, 0x00, 0x00];
        Assert.Equal(2, ServiceProbes.ParseRdpConfirm(nla, out _));
        byte[] old = [0x03, 0x00, 0x00, 0x0B, 0x06, 0xD0, 0, 0, 0x12, 0x34, 0x00];
        Assert.Equal(0, ServiceProbes.ParseRdpConfirm(old, out _));
        Assert.Equal(-1, ServiceProbes.ParseRdpConfirm("HTTP/1.1 400 Bad"u8.ToArray(), out _));
        Assert.Equal(19, ServiceProbes.RdpConnectionRequest().Length);
    }

    [Fact]
    public void CredSspMessage_RoundTrips()
    {
        var token = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var msg = new LoginChecks.TsRequest(6, token, [1, 2, 3], null, new byte[32]);
        var back = LoginChecks.TsRequest.Decode(LoginChecks.TsRequest.Encode(msg));
        Assert.Equal(6, back.Version);
        Assert.Equal(token, back.NegoToken);
        Assert.Equal([1, 2, 3], back.PubKeyAuth);
        Assert.Equal(32, back.ClientNonce!.Length);
        var refused = LoginChecks.TsRequest.Decode(LoginChecks.TsRequest.Encode(new(6, null, null, 0xC000006D, null)));
        Assert.Equal(0xC000006Du, refused.ErrorCode);
        Assert.Equal("wrong user name or password", LoginChecks.NtStatusText(refused.ErrorCode!.Value));
    }

    [Fact]
    public void CredSspMessage_ReadsFromAStream()
    {
        var bytes = LoginChecks.TsRequest.Encode(new(5, new byte[200], null, null, null));
        var read = LoginChecks.TsRequest.ReadAsync(new MemoryStream(bytes), default).GetAwaiter().GetResult();
        Assert.Equal(5, read!.Version);
        Assert.Equal(200, read.NegoToken!.Length);
        Assert.Null(LoginChecks.TsRequest.ReadAsync(new MemoryStream(bytes[..10]), default).GetAwaiter().GetResult());
    }

    [Fact]
    public void UserNames_SplitIntoDomain()
    {
        Assert.Equal(("ann", "CORP"), LoginChecks.SplitUser(@"CORP\ann", null));
        Assert.Equal(("ann", "CORP"), LoginChecks.SplitUser("ann", "CORP"));
        Assert.Equal(("ann@corp.local", null), LoginChecks.SplitUser("ann@corp.local", null));
    }

    [Fact]
    public void NetBiosNodeStatus_GivesNameAndMac()
    {
        var req = NameLookups.NodeStatusRequest(0x1234);
        Assert.Equal(50, req.Length);
        var r = new List<byte> { 0x12, 0x34, 0x84, 0x00, 0, 0, 0, 1, 0, 0, 0, 0 };
        r.AddRange(req[12..46]);                 // the name, echoed
        r.AddRange([0x00, 0x21, 0x00, 0x01, 0, 0, 0, 0]);
        var names = new List<byte>();
        void Name(string n, byte suffix, bool group)
        {
            names.AddRange(Encoding.ASCII.GetBytes(n.PadRight(15)));
            names.Add(suffix);
            names.AddRange([(byte)(group ? 0x84 : 0x04), 0x00]);
        }
        Name("WORKGROUP", 0x00, true);
        Name("FILESRV01", 0x00, false);
        Name("FILESRV01", 0x20, false);
        var data = new List<byte> { 3 };
        data.AddRange(names);
        data.AddRange([0x00, 0x15, 0x5D, 0x01, 0x02, 0x03]);
        r.AddRange([(byte)(data.Count >> 8), (byte)data.Count]);
        r.AddRange(data);
        var (name, mac) = NameLookups.ParseNodeStatus(r.ToArray(), 0x1234);
        Assert.Equal("FILESRV01", name);
        Assert.Equal("00:15:5D:01:02:03", mac);
    }

    [Fact]
    public void HttpReplies_AreParsed()
    {
        var r = ServiceProbes.ParseHttp("HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"x\"\r\nServer: lighttpd\r\n\r\n<title>Router</title>")!;
        Assert.Equal(401, r.Status);
        Assert.Equal("lighttpd", r.Header("Server"));
        Assert.Null(ServiceProbes.ParseHttp("SSH-2.0-OpenSSH"));
    }

    // ── a scan against servers on this machine ──────────────────────────────────────────────────────────────

    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        public int Port { get; }

        public FakeServer(Func<NetworkStream, Task> handle)
        {
            _l.Start();
            Port = ((IPEndPoint)_l.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient c;
                    try { c = await _l.AcceptTcpClientAsync(_cts.Token); } catch { return; }
                    _ = Task.Run(async () => { using (c) { try { await handle(c.GetStream()); } catch { } } });
                }
            });
        }

        public void Dispose() { _cts.Cancel(); _l.Stop(); }
    }

    private static async Task<string> ReadRequest(NetworkStream s)
    {
        var buf = new byte[4096];
        var sb = new StringBuilder();
        while (!sb.ToString().Contains("\r\n\r\n"))
        {
            var n = await s.ReadAsync(buf);
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
        }
        return sb.ToString();
    }

    [Fact]
    public async Task Scan_IdentifiesServicesAndNamesTheDevice()
    {
        using var ssh = new FakeServer(async s => { await s.WriteAsync("SSH-2.0-OpenSSH_9.2p1 Debian-2+deb12u3\r\n"u8.ToArray()); await Task.Delay(2000); });
        using var web = new FakeServer(async s =>
        {
            var req = await ReadRequest(s);
            var body = req.StartsWith("GET / ") ? "HTTP/1.1 302 Found\r\nLocation: /ui/\r\nContent-Length: 0\r\n\r\n"
                : "HTTP/1.1 200 OK\r\nServer: pve-api-daemon/3.0\r\nContent-Type: text/html\r\n\r\n<html><head><title>pve1 - Proxmox Virtual Environment</title></head></html>";
            await s.WriteAsync(Encoding.ASCII.GetBytes(body));
        });
        using var rdp = new FakeServer(async s =>
        {
            var buf = new byte[19];
            await s.ReadExactlyAsync(buf);
            // Connection Confirm choosing standard RDP security (no TLS to set up in a test).
            await s.WriteAsync(new byte[] { 0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0, 0, 0x12, 0x34, 0x00, 0x02, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00 });
            await Task.Delay(500);
        });
        using var junk = new FakeServer(async s => { await Task.Delay(100); });   // accepts, says nothing
        var closed = FreePort();

        ScanService S(string id, int port, EntryKind k, ProbeKind p) => new(id, id, port, k, p, true);
        var job = new ScanJob
        {
            Targets = [new ScanTarget("127.0.0.1", null, "Lab")],
            Services = [S("ssh", ssh.Port, EntryKind.Ssh, ProbeKind.Ssh), S("http", web.Port, EntryKind.Web, ProbeKind.Http),
                        S("rdp", rdp.Port, EntryKind.Rdp, ProbeKind.Rdp), S("vnc", junk.Port, EntryKind.Vnc, ProbeKind.Vnc),
                        S("https", closed, EntryKind.Web, ProbeKind.Https)],
        };
        var found = new List<ScanHost>();
        var scanner = new NetworkScanner { DialerFor = _ => NetworkScanner.DirectDialer(TimeSpan.FromSeconds(1)) };
        ServiceProbes.ReadTimeout = TimeSpan.FromSeconds(2);
        await scanner.RunAsync(job, h => { lock (found) found.Add(h); }, null, CancellationToken.None);

        var host = Assert.Single(found);
        Assert.Equal("Lab", host.Range);
        Assert.Equal(4, host.Services.Count);
        var sshF = host.Services.Single(f => f.Port == ssh.Port);
        Assert.True(sshF.Confirmed);
        Assert.Equal("OpenSSH 9.2p1", sshF.Product);
        var webF = host.Services.Single(f => f.Port == web.Port);
        Assert.True(webF.Confirmed);
        Assert.Equal("pve1 - Proxmox Virtual Environment", webF.Title);
        Assert.True(host.Services.Single(f => f.Port == rdp.Port).Confirmed);
        Assert.False(host.Services.Single(f => f.Port == junk.Port).Confirmed);
        Assert.Equal("proxmox", host.Vendor);             // the web page beats the Debian SSH banner
        // The page title names it; on Windows, reverse DNS for 127.0.0.1 also gives the machine name, which ranks higher.
        Assert.Contains(host.Names, n => n.Name == "pve1" && n.Source == NameSource.WebCertificate);
    }

    [Fact]
    public async Task Scan_IgnoresAFirewallThatAcceptsEverything()
    {
        var servers = Enumerable.Range(0, 4).Select(_ => new FakeServer(async s => await Task.Delay(100))).ToList();
        try
        {
            var job = new ScanJob
            {
                Targets = [new ScanTarget("127.0.0.1", null)],
                Services = servers.Select((x, i) => new ScanService($"s{i}", "x", x.Port, EntryKind.Ssh, ProbeKind.Ssh, true)).ToList(),
            };
            var found = new List<ScanHost>();
            ServiceProbes.ReadTimeout = TimeSpan.FromSeconds(1);
            await new NetworkScanner { DialerFor = _ => NetworkScanner.DirectDialer(TimeSpan.FromSeconds(1)) }
                .RunAsync(job, found.Add, null, CancellationToken.None);
            Assert.Empty(found);
        }
        finally { servers.ForEach(s => s.Dispose()); }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    // ── duplicates and the entries made ─────────────────────────────────────────────────────────────────────

    private static ScanHost Host(string ip, params ServiceFinding[] services)
    {
        var h = new ScanHost { Address = ip, Range = "Lab", Site = null };
        h.Services.AddRange(services);
        return h;
    }

    private static ServiceFinding F(EntryKind k, int port, bool tls = false, Guid? cred = null) =>
        new() { Service = new ScanService("x", "x", port, k, ProbeKind.Auto, true), Kind = k, Confirmed = true, Tls = tls, CredentialId = cred };

    [Fact]
    public void Index_FindsEntriesByIpNameOrResolvedName()
    {
        var byIp = new Entry { Kind = EntryKind.Ssh, Name = "a", Endpoints = { new HostEndpoint("10.0.0.5", 22) } };
        var byName = new Entry { Kind = EntryKind.Rdp, Name = "b", Endpoints = { new HostEndpoint("dc01.corp.local") } };
        var web = new Entry { Kind = EntryKind.Web, Name = "c", Web = new WebSettings { Url = "https://10.0.0.6:8006/" } };
        var resolved = new Dictionary<string, string[]> { ["dc01.corp.local"] = ["10.0.0.7"] };
        var index = new ScanIndex([byIp, byName, web], resolved);

        Assert.Same(byIp, index.Find(Host("10.0.0.5"), F(EntryKind.Ssh, 22)));
        Assert.Null(index.Find(Host("10.0.0.5"), F(EntryKind.Ssh, 2222)));
        Assert.Null(index.Find(Host("10.0.0.5"), F(EntryKind.Rdp, 3389)));
        Assert.Same(byName, index.Find(Host("10.0.0.7"), F(EntryKind.Rdp, 3389)));
        var named = Host("10.0.0.99");
        named.AddName("DC01", NameSource.NetBios);
        Assert.Same(byName, index.Find(named, F(EntryKind.Rdp, 3389)));
        Assert.Same(web, index.Find(Host("10.0.0.6"), F(EntryKind.Web, 8006, tls: true)));
        Assert.Equal(["dc01.corp.local"], ScanIndex.NamesToResolve([byIp, byName, web]));
    }

    [Fact]
    public void Plan_MakesEntriesWithLoginsFoldersAndSites()
    {
        var cred = Guid.NewGuid();
        var lab = new Entry { Kind = EntryKind.Folder, Name = "Homelab" };
        var h = Host("10.0.0.5", F(EntryKind.Ssh, 22, cred: cred), F(EntryKind.Web, 443, tls: true), F(EntryKind.Web, 8006, tls: true));
        h.Vendor = "proxmox";
        h.Os = "Proxmox VE";
        h.Mac = "00:11:22:33:44:55";
        h.AddName("pve1.lab.local", NameSource.DnsConfirmed);
        var remote = new ScanHost { Address = "192.168.50.10", Range = "Office", Site = "office" };
        remote.Services.Add(F(EntryKind.Rdp, 3389));

        var plan = ScanImport.Plan(
            [new ScanChoice(h, "pve1", h.Services), new ScanChoice(remote, "srv", remote.Services)],
            [lab],
            new ScanEntryOptions { FolderId = lab.Id, FolderPerRange = true, Address = ScanAddressChoice.DnsNameThenIp, User = "me", Today = new DateTime(2026, 12, 8) });

        Assert.Equal(2, plan.NewFolders.Count);
        var office = plan.NewFolders.Single(f => f.Name == "Office");
        Assert.Equal("office", office.Connection!.GatewaySite);
        Assert.Equal(lab.Id, office.ParentId);
        Assert.Null(plan.NewFolders.Single(f => f.Name == "Lab").Connection);

        var ssh = plan.NewEntries.Single(e => e.Kind == EntryKind.Ssh);
        Assert.Equal("pve1", ssh.Name);
        Assert.Equal(LoginSource.Saved, ssh.Login);
        Assert.Equal(cred, ssh.CredentialId);
        Assert.Equal(["pve1.lab.local", "10.0.0.5"], ssh.Endpoints.Select(e => e.Host));
        Assert.Equal("proxmox", ssh.Icon);
        Assert.Equal("00:11:22:33:44:55", ssh.Connection!.MacAddress);
        Assert.StartsWith("Found by network scan on 2026-12-08: Proxmox VE", ssh.Description);

        var webs = plan.NewEntries.Where(e => e.Kind == EntryKind.Web).ToList();
        Assert.Equal(["https://pve1.lab.local/", "https://pve1.lab.local:8006/"], webs.Select(e => e.Web!.Url));
        Assert.Equal(["pve1 :443", "pve1 :8006"], webs.Select(e => e.Name));

        var rdp = plan.NewEntries.Single(e => e.Kind == EntryKind.Rdp);
        Assert.Null(rdp.Connection);   // the folder carries the site
        Assert.Equal(office.Id, rdp.ParentId);
        Assert.Equal(LoginSource.None, rdp.Login);
    }

    [Fact]
    public void Plan_InheritsTheFolderLogin()
    {
        var folder = new Entry { Kind = EntryKind.Folder, Name = "Servers", Login = LoginSource.Saved, CredentialId = Guid.NewGuid() };
        var h = Host("10.0.0.9", F(EntryKind.Rdp, 3389));
        var plan = ScanImport.Plan([new ScanChoice(h, "srv9", h.Services)], [folder], new ScanEntryOptions { FolderId = folder.Id });
        var e = Assert.Single(plan.NewEntries);
        Assert.Equal(LoginSource.Inherited, e.Login);
        Assert.Equal(["10.0.0.9"], e.Endpoints.Select(x => x.Host));
        Assert.Equal(3389, e.Endpoints[0].Port);
    }

    private sealed class Rot : RemoteMan.Core.Security.ISecretProtector
    {
        public string Protect(string p) => "enc:" + p;
        public string Unprotect(string p) => p[4..];
    }

    [Fact]
    public void TypedLogins_BecomeCredentialsOrStayInTheEntry()
    {
        var typed = new ScanCredential(Guid.NewGuid(), ScanImport.TypedLoginName("admin", "CORP"), "admin", "CORP", "pw1", null, null);
        var unused = new ScanCredential(Guid.NewGuid(), "root", "root", null, "pw2", null, null);
        var lab = new Entry { Kind = EntryKind.Folder, Name = "Lab" };
        Assert.Equal(@"CORP\admin", typed.Name);

        ScanPlan Fresh()
        {
            var h = Host("10.0.0.5", F(EntryKind.Rdp, 3389, cred: typed.Id), F(EntryKind.Ssh, 22));
            return ScanImport.Plan([new ScanChoice(h, "srv", h.Services)], [lab], new ScanEntryOptions { FolderId = lab.Id });
        }

        var saved = ScanImport.WithTypedLogins(Fresh(), [typed, unused], true, lab.Id, [lab], new Rot());
        var folder = Assert.Single(saved.NewFolders);
        Assert.Equal("Credentials", folder.Name);
        Assert.Equal(lab.Id, folder.ParentId);
        var cred = Assert.Single(saved.NewEntries, e => e.Kind == EntryKind.Credential);   // the unused one isn't saved
        Assert.Equal(typed.Id, cred.Id);
        Assert.Equal(folder.Id, cred.ParentId);
        Assert.Equal("enc:pw1", cred.Credential!.ProtectedPassword);
        Assert.Equal("CORP", cred.Credential.Domain);
        Assert.Equal(EntryKind.Credential, saved.NewEntries[0].Kind);   // saved before the entries that link it
        Assert.Equal(typed.Id, saved.NewEntries.Single(e => e.Kind == EntryKind.Rdp).CredentialId);

        var embedded = ScanImport.WithTypedLogins(Fresh(), [typed], false, lab.Id, [lab], new Rot());
        Assert.Empty(embedded.NewFolders);
        var rdp = embedded.NewEntries.Single(e => e.Kind == EntryKind.Rdp);
        Assert.Equal(LoginSource.Embedded, rdp.Login);
        Assert.Null(rdp.CredentialId);
        Assert.Equal("admin", rdp.Credential!.UserName);
        Assert.Equal("enc:pw1", rdp.Credential.ProtectedPassword);
        Assert.Null(embedded.NewEntries.Single(e => e.Kind == EntryKind.Ssh).Credential);
    }
}
