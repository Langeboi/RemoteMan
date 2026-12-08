using System.Net;
using RemoteMan.Core.Model;
using RemoteMan.Core.Networking;
using RemoteMan.Core.Security;

namespace RemoteMan.Core.Discovery;

/// <summary>
/// What's already in RemoteMan, by address: a found service is a duplicate when an entry of the same kind points
/// at the same port of this device, whether that entry uses the IP, the full name or the short name, or a DNS name
/// that resolves to the IP.
/// </summary>
public sealed class ScanIndex
{
    private readonly Dictionary<(string Host, EntryKind Kind, int Port), Entry> _byService = new();
    private readonly Dictionary<string, List<Entry>> _byHost = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="resolved">Names used by entries and the addresses they resolve to (looked up before the scan).</param>
    public ScanIndex(IEnumerable<Entry> entries, IReadOnlyDictionary<string, string[]>? resolved = null)
    {
        foreach (var e in entries.Where(e => !e.Deleted && e.IsConnectable))
        {
            foreach (var (host, port) in Targets(e))
            {
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { host };
                if (!IPAddress.TryParse(host, out _))
                {
                    keys.Add(HostNames.Short(host));
                    if (resolved?.TryGetValue(host, out var ips) == true) foreach (var ip in ips) keys.Add(ip);
                }
                foreach (var k in keys)
                {
                    _byService.TryAdd((k.ToLowerInvariant(), Group(e.Kind), port), e);
                    if (!_byHost.TryGetValue(k, out var list)) _byHost[k] = list = new();
                    if (!list.Contains(e)) list.Add(e);
                }
            }
        }
    }

    /// <summary>Every host name the entries use (to resolve before matching).</summary>
    public static IReadOnlyList<string> NamesToResolve(IEnumerable<Entry> entries) =>
        entries.Where(e => !e.Deleted && e.IsConnectable).SelectMany(Targets).Select(t => t.Host)
            .Where(h => !IPAddress.TryParse(h, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>SFTP sits on SSH's port but is a different entry; everything else matches by its own kind.</summary>
    private static EntryKind Group(EntryKind k) => k;

    private static IEnumerable<(string Host, int Port)> Targets(Entry e)
    {
        if (e.Kind == EntryKind.Web)
        {
            var t = WebEndpoints.For(e);
            if (t.Main is { } m) yield return (m.Host.Trim('[', ']'), m.Port);
            foreach (var f in t.Fallbacks) yield return (f.Host.Trim('[', ']'), f.Port);
            yield break;
        }
        var dflt = Entry.DefaultPort(e.Kind);
        foreach (var raw in e.Endpoints.Where(x => !string.IsNullOrWhiteSpace(x.Host)))
        {
            var ep = EndpointResolver.Clean(raw) ?? raw;
            yield return (ep.Host.Trim('[', ']'), ep.Port > 0 ? ep.Port : dflt);
        }
    }

    private static IEnumerable<string> Keys(ScanHost h)
    {
        yield return h.Address;
        foreach (var n in h.Names.ToList())
        {
            yield return n.Name;
            yield return HostNames.Short(n.Name);
        }
    }

    /// <summary>The entry this found service already has, or null.</summary>
    public Entry? Find(ScanHost host, ServiceFinding f)
    {
        foreach (var k in Keys(host))
            if (_byService.TryGetValue((k.ToLowerInvariant(), Group(f.Kind), f.Port), out var e)) return e;
        return null;
    }

    /// <summary>Entries of any kind pointing at this device.</summary>
    public IReadOnlyList<Entry> AtHost(ScanHost host) =>
        Keys(host).SelectMany(k => _byHost.TryGetValue(k, out var l) ? l : []).Distinct().ToList();
}

public enum ScanAddressChoice
{
    /// <summary>The IP address that answered.</summary>
    Ip = 0,
    /// <summary>The DNS name when DNS knows the device (forward and back), with the IP as fallback.</summary>
    DnsNameThenIp = 1,
}

/// <summary>A found device and what to make of it.</summary>
public sealed record ScanChoice(ScanHost Host, string Name, IReadOnlyList<ServiceFinding> Services);

public sealed class ScanEntryOptions
{
    /// <summary>Folder the entries go in (or under, with <see cref="FolderPerRange"/>); null = top level.</summary>
    public Guid? FolderId { get; init; }
    /// <summary>A folder per scanned range ("Lab (10.0.10.0/24)") inside <see cref="FolderId"/>.</summary>
    public bool FolderPerRange { get; init; }
    public ScanAddressChoice Address { get; init; }
    public string? User { get; init; }
    /// <summary>Today's date, for the description.</summary>
    public DateTime Today { get; init; } = DateTime.Today;
}

public sealed record ScanPlan(IReadOnlyList<Entry> NewFolders, IReadOnlyList<Entry> NewEntries);

public static class ScanImport
{
    /// <summary>The name a device gets by default: its best-known name without the domain, or its address.</summary>
    public static string DefaultName(ScanHost host)
    {
        if (host.BestName is { } n) return n.Source is NameSource.Typed ? n.Name : HostNames.Short(n.Name);
        return host.Address;
    }

    /// <summary>
    /// Whether a found service starts ticked: it answered like its protocol, isn't in RemoteMan yet, and isn't an
    /// HTTP port that only sends you to the HTTPS one.
    /// </summary>
    public static bool SuggestByDefault(ServiceFinding f, Entry? existing) =>
        existing is null && f.Confirmed && !f.RedirectsToHttps;

    public static ScanPlan Plan(IEnumerable<ScanChoice> chosen, IEnumerable<Entry> entries, ScanEntryOptions o,
        Func<Guid?, (string Site, bool Always)?>? gatewayOfFolder = null)
    {
        var all = entries.Where(e => !e.Deleted).ToList();
        var folders = new List<Entry>();
        var made = new List<Entry>();

        Guid? FolderFor(ScanHost h)
        {
            if (!o.FolderPerRange || string.IsNullOrWhiteSpace(h.Range)) return o.FolderId;
            var name = h.Range!.Trim();
            var hit = all.Concat(folders).FirstOrDefault(e => e.Kind == EntryKind.Folder && e.ParentId == o.FolderId
                && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                hit = new Entry { Kind = EntryKind.Folder, Name = name, ParentId = o.FolderId, CreatedBy = o.User };
                // Devices behind a gateway site: the folder says so, and everything inside follows.
                if (h.Site is { Length: > 0 } site && !string.Equals(gatewayOfFolder?.Invoke(o.FolderId)?.Site, site, StringComparison.OrdinalIgnoreCase))
                    hit.Connection = new ConnectionSettings { GatewaySite = site };
                folders.Add(hit);
            }
            return hit.Id;
        }

        Entry? FolderEntry(Guid? id) => id is { } g ? all.Concat(folders).FirstOrDefault(e => e.Id == g) : null;

        foreach (var c in chosen)
        {
            var h = c.Host;
            var parent = FolderFor(h);
            var parentEntry = FolderEntry(parent);
            var folderSite = parentEntry?.Connection?.GatewaySite ?? gatewayOfFolder?.Invoke(parent)?.Site;
            var folderHasLogin = parentEntry is not null && parentEntry.Login != LoginSource.None;

            var dnsName = o.Address == ScanAddressChoice.DnsNameThenIp
                ? h.Names.Where(n => n.Source == NameSource.DnsConfirmed).Select(n => n.Name).FirstOrDefault()
                : null;
            var hosts = dnsName is not null ? new[] { dnsName, h.Address } : [h.Address];
            var webCount = c.Services.Count(s => s.Kind == EntryKind.Web);

            foreach (var f in c.Services)
            {
                var e = new Entry
                {
                    Kind = f.Kind,
                    Name = f.Kind == EntryKind.Web && webCount > 1 ? $"{c.Name} :{f.Port}" : c.Name,
                    ParentId = parent,
                    CreatedBy = o.User,
                    Icon = h.Vendor,
                    Description = Describe(h, f, o.Today),
                };
                if (f.CredentialId is { } cred) { e.Login = LoginSource.Saved; e.CredentialId = cred; }
                else if (folderHasLogin) e.Login = LoginSource.Inherited;

                switch (f.Kind)
                {
                    case EntryKind.Web:
                        e.Web = new WebSettings { Url = f.Url.Replace("{host}", UrlHost(hosts[0])) };
                        foreach (var extra in hosts.Skip(1)) e.Endpoints.Add(new HostEndpoint(extra, f.Port));
                        break;
                    default:
                        foreach (var x in hosts) e.Endpoints.Add(new HostEndpoint(x, f.Port));
                        switch (f.Kind)
                        {
                            case EntryKind.Rdp: e.Rdp = new RdpSettings(); break;
                            case EntryKind.Ssh or EntryKind.Telnet: e.Ssh = new SshSettings(); break;
                            case EntryKind.Vnc: e.Vnc = new VncSettings(); break;
                            case EntryKind.PowerShell: e.PowerShell = new PowerShellSettings(); break;
                        }
                        break;
                }
                var needsSite = h.Site is { Length: > 0 } site && !string.Equals(folderSite, site, StringComparison.OrdinalIgnoreCase);
                if (needsSite || h.Mac is not null)
                {
                    e.Connection = new ConnectionSettings();
                    if (needsSite) e.Connection.GatewaySite = h.Site;
                    if (h.Mac is not null) e.Connection.MacAddress = h.Mac;
                }
                made.Add(e);
            }
        }
        return new ScanPlan(folders, made);
    }

    /// <summary>
    /// Logins typed into the scan window (not saved credentials) that worked: saved as credential entries in the
    /// folder's "Credentials" folder and linked, or with <paramref name="saveAsCredentials"/> off, typed into each
    /// entry itself. The password is encrypted with the data source's protector either way.
    /// </summary>
    public static ScanPlan WithTypedLogins(ScanPlan plan, IReadOnlyList<ScanCredential> typed, bool saveAsCredentials, Guid? folderId,
        IEnumerable<Entry> entries, ISecretProtector protector, string? user = null)
    {
        var used = typed.Where(t => plan.NewEntries.Any(e => e.CredentialId == t.Id)).ToList();
        if (used.Count == 0) return plan;
        CredentialData Data(ScanCredential t) => new()
        {
            Type = CredentialType.Password,
            UserName = t.UserName,
            Domain = string.IsNullOrWhiteSpace(t.Domain) ? null : t.Domain,
            ProtectedPassword = string.IsNullOrEmpty(t.Password) ? null : protector.Protect(t.Password),
        };

        var folders = plan.NewFolders.ToList();
        var credentials = new List<Entry>();
        if (saveAsCredentials)
        {
            var parent = CredentialFolders.PlaceNewCredential(folderId, entries.Concat(folders), out var newFolder);
            if (newFolder is not null) { newFolder.CreatedBy = user; folders.Add(newFolder); }
            foreach (var t in used)
                credentials.Add(new Entry { Id = t.Id, Kind = EntryKind.Credential, Name = t.Name, ParentId = parent, CreatedBy = user, Credential = Data(t) });
        }
        else
        {
            foreach (var e in plan.NewEntries)
            {
                if (used.FirstOrDefault(t => t.Id == e.CredentialId) is not { } t) continue;
                e.Login = LoginSource.Embedded;
                e.CredentialId = null;
                e.Credential = Data(t);
            }
        }
        return new ScanPlan(folders, credentials.Concat(plan.NewEntries).ToList());
    }

    /// <summary>"CORP\ann" or "ann" for a typed login's name.</summary>
    public static string TypedLoginName(string user, string? domain) =>
        string.IsNullOrWhiteSpace(domain) || user.Contains('\\') || user.Contains('@') ? user : $"{domain.Trim()}\\{user}";

    private static string UrlHost(string host) =>
        IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{host}]" : host;

    private static string Describe(ScanHost h, ServiceFinding f, DateTime today)
    {
        var parts = new List<string>();
        if (h.Os is { Length: > 0 } os) parts.Add(os);
        if (f.Product is { Length: > 0 } p && !string.Equals(p, h.Os, StringComparison.OrdinalIgnoreCase)) parts.Add(p);
        var what = parts.Count > 0 ? ": " + string.Join(", ", parts) : "";
        return $"Found by network scan on {today:yyyy-MM-dd}{what}";
    }
}
