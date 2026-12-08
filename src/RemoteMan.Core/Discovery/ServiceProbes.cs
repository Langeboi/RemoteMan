using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using RemoteMan.Core.Model;

namespace RemoteMan.Core.Discovery;

/// <summary>Opens a TCP stream to host:port, directly or through the gateway.</summary>
public delegate Task<Stream> Dialer(string host, int port, CancellationToken ct);

/// <summary>What one probe learned beyond the service itself.</summary>
public sealed class ProbeExtras
{
    public string? CertificateName { get; set; }
    public string? CertificateText { get; set; }
    public string? RdpCertificateName { get; set; }
    public string? SshBanner { get; set; }
    public string? Server { get; set; }
    /// <summary>Plain HTTP that sends you straight to HTTPS on the same host.</summary>
    public bool RedirectsToHttps { get; set; }
}

/// <summary>
/// Talks just enough of each protocol to be sure what answered: an open port alone can be a firewall that
/// accepts everything. Nothing here logs in (see <see cref="LoginChecks"/> for that).
/// </summary>
public static class ServiceProbes
{
    public static TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(4);

    public static async Task<(ServiceFinding Finding, ProbeExtras Extras)> IdentifyAsync(Dialer dial, string host, ScanService service, CancellationToken ct)
    {
        var f = new ServiceFinding { Service = service, Kind = service.Kind };
        var x = new ProbeExtras();
        try
        {
            switch (service.Probe)
            {
                case ProbeKind.Ssh: await SshAsync(dial, host, f, x, ct); break;
                case ProbeKind.Rdp: await RdpAsync(dial, host, f, x, ct); break;
                case ProbeKind.Https: await HttpAsync(dial, host, f, x, tls: true, ct); break;
                case ProbeKind.Http: await HttpAsync(dial, host, f, x, tls: false, ct); break;
                case ProbeKind.Vnc: await VncAsync(dial, host, f, ct); break;
                case ProbeKind.Telnet: await TelnetAsync(dial, host, f, ct); break;
                case ProbeKind.WinRm: await WinRmAsync(dial, host, f, ct); break;
                case ProbeKind.Open: f.Confirmed = true; f.Product = service.Label; break;
                case ProbeKind.Auto: await AutoAsync(dial, host, f, x, ct); break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Open, but it didn't speak the protocol (or hung up): stays unconfirmed.
        }
        return (f, x);
    }

    // ── SSH ────────────────────────────────────────────────────────────────────────────────────────────────

    private static async Task SshAsync(Dialer dial, string host, ServiceFinding f, ProbeExtras x, CancellationToken ct)
    {
        await using var s = await dial(host, f.Port, ct);
        var text = await ReadTextAsync(s, 2048, ReadTimeout, untilNewLineAfter: "SSH-", ct);
        ApplySshBanner(text, f, x);
    }

    private static bool ApplySshBanner(string text, ServiceFinding f, ProbeExtras x)
    {
        var line = text.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("SSH-", StringComparison.Ordinal));
        if (line is null) return false;
        f.Kind = EntryKind.Ssh;
        f.Confirmed = true;
        x.SshBanner = line;
        f.Product = Fingerprint.FromSshBanner(line).Product;
        return true;
    }

    // ── RDP ────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>TPKT + X.224 Connection Request + RDP_NEG_REQ asking for TLS or CredSSP (NLA).</summary>
    public static byte[] RdpConnectionRequest(uint protocols = 0x03) =>
    [
        0x03, 0x00, 0x00, 0x13,                         // TPKT, 19 bytes
        0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00,       // X.224 CR
        0x01, 0x00, 0x08, 0x00,                         // RDP_NEG_REQ, length 8
        (byte)protocols, (byte)(protocols >> 8), (byte)(protocols >> 16), (byte)(protocols >> 24),
    ];

    /// <summary>The server's choice from an X.224 Connection Confirm: -1 = not RDP, 0 = RDP security, 1 = TLS, 2/8 = CredSSP.</summary>
    public static int ParseRdpConfirm(ReadOnlySpan<byte> r, out uint failureCode)
    {
        failureCode = 0;
        if (r.Length < 11 || r[0] != 0x03 || r[1] != 0x00 || (r[5] & 0xF0) != 0xD0) return -1;
        if (r.Length < 19) return 0;   // no negotiation reply: old server, standard RDP security
        var type = r[11];
        var value = (uint)(r[15] | r[16] << 8 | r[17] << 16 | r[18] << 24);
        if (type == 0x02) return (int)value;
        if (type == 0x03) { failureCode = value; return 0; }
        return 0;
    }

    private static async Task RdpAsync(Dialer dial, string host, ServiceFinding f, ProbeExtras x, CancellationToken ct)
    {
        await using var s = await dial(host, f.Port, ct);
        await s.WriteAsync(RdpConnectionRequest(), ct);
        var reply = await ReadExactlyUpToAsync(s, 19, ReadTimeout, ct);
        var selected = ParseRdpConfirm(reply, out _);
        if (selected < 0) return;
        f.Kind = EntryKind.Rdp;
        f.Confirmed = true;
        f.Nla = (selected & 0x0A) != 0;
        f.Product = f.Nla ? "RDP with NLA" : selected == 1 ? "RDP (TLS)" : "RDP";
        if (selected is 1 or 2 or 8)
        {
            // The certificate of a Windows RDP listener is issued to the computer's own name.
            var cert = await TlsCertificateAsync(s, host, ct);
            if (cert is not null)
            {
                x.RdpCertificateName = CertificateNames(cert).FirstOrDefault();
                cert.Dispose();
            }
        }
    }

    // ── HTTP(S) ────────────────────────────────────────────────────────────────────────────────────────────

    public sealed record HttpReply(int Status, Dictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    private static async Task HttpAsync(Dialer dial, string host, ServiceFinding f, ProbeExtras x, bool tls, CancellationToken ct)
    {
        var path = "/";
        for (var hop = 0; hop < 3; hop++)
        {
            var (reply, cert) = await GetAsync(dial, host, f.Port, tls, path, null, ct);
            if (cert is not null)
            {
                x.CertificateName ??= CertificateNames(cert).FirstOrDefault();
                x.CertificateText ??= cert.Subject + " " + cert.Issuer;
                cert.Dispose();
            }
            if (reply is null)
            {
                // TLS on a plain port or the other way round: a custom port tries the other scheme.
                return;
            }
            f.Kind = EntryKind.Web;
            f.Tls = tls;
            f.Confirmed = true;
            x.Server ??= reply.Header("server");
            if (reply.Status == 401 && (reply.Header("www-authenticate") ?? "").StartsWith("Basic", StringComparison.OrdinalIgnoreCase)) f.BasicAuth = true;
            f.Title ??= Fingerprint.HtmlTitle(reply.Body);

            if (reply.Status is >= 300 and < 400 && reply.Header("location") is { } loc)
            {
                // "/ui/" first: on Linux it would also parse as an absolute file:// URI.
                if (loc.StartsWith('/') && !loc.StartsWith("//", StringComparison.Ordinal)) path = loc;
                else if (Uri.TryCreate(loc, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
                {
                    var sameHost = string.Equals(abs.Host.Trim('[', ']'), host, StringComparison.OrdinalIgnoreCase);
                    if (!tls && abs.Scheme == "https" && sameHost) { x.RedirectsToHttps = true; break; }
                    if (!sameHost || abs.Port != f.Port || (abs.Scheme == "https") != tls) break;
                    path = abs.PathAndQuery;
                }
                else break;
                continue;
            }
            // A page that loads its login with JavaScript ("<script>location='/ui/'") has no title: that's fine.
            break;
        }
        var server = x.Server is { Length: > 0 } sv ? sv : null;
        f.Product = f.Title ?? server ?? (f.Tls ? "HTTPS" : "HTTP");
    }

    /// <summary>One GET (or another method). Null reply when the other side doesn't speak HTTP (or TLS when asked for).</summary>
    public static async Task<(HttpReply? Reply, X509Certificate2? Certificate)> GetAsync(Dialer dial, string host, int port, bool tls, string path,
        string? authorization, CancellationToken ct, string method = "GET")
    {
        await using var raw = await dial(host, port, ct);
        Stream s = raw;
        X509Certificate2? cert = null;
        SslStream? ssl = null;
        try
        {
            if (tls)
            {
                ssl = new SslStream(raw, leaveInnerStreamOpen: true);
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(ReadTimeout);
                try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = HostHeader(host), RemoteCertificateValidationCallback = (_, c, _, _) => { if (c is not null && cert is null) cert = new X509Certificate2(c); return true; } }, t.Token); }
                catch (Exception ex) when (ex is System.Security.Authentication.AuthenticationException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    return (null, cert);
                }
                s = ssl;
            }
            var hostHeader = port == (tls ? 443 : 80) ? HostHeader(host) : $"{HostHeader(host)}:{port}";
            var req = new StringBuilder()
                .Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n")
                .Append("Host: ").Append(hostHeader).Append("\r\n")
                .Append("User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) RemoteMan-Scan\r\n")
                .Append("Accept: text/html,*/*\r\n");
            if (authorization is not null) req.Append("Authorization: ").Append(authorization).Append("\r\n");
            if (method != "GET") req.Append("Content-Length: 0\r\n");
            req.Append("Connection: close\r\n\r\n");
            await s.WriteAsync(Encoding.ASCII.GetBytes(req.ToString()), ct);
            var text = await ReadTextAsync(s, 96 * 1024, ReadTimeout, untilNewLineAfter: null, ct, stopAt: "</title>");
            return (ParseHttp(text), cert);
        }
        finally
        {
            if (ssl is not null) await ssl.DisposeAsync();
        }
    }

    private static string HostHeader(string host) => System.Net.IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{host}]" : host;

    public static HttpReply? ParseHttp(string text)
    {
        var m = Regex.Match(text, @"^HTTP/\d(?:\.\d)?\s+(\d{3})");
        if (!m.Success) return null;
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = end > 0 ? text[..end] : text;
        var body = end > 0 ? text[(end + 4)..] : "";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in head.Split("\r\n").Skip(1))
        {
            var i = line.IndexOf(':');
            if (i > 0) headers.TryAdd(line[..i].Trim(), line[(i + 1)..].Trim());
        }
        return new HttpReply(int.Parse(m.Groups[1].Value), headers, body);
    }

    // ── VNC, Telnet, WinRM ─────────────────────────────────────────────────────────────────────────────────

    private static async Task VncAsync(Dialer dial, string host, ServiceFinding f, CancellationToken ct)
    {
        await using var s = await dial(host, f.Port, ct);
        var text = await ReadTextAsync(s, 12, ReadTimeout, untilNewLineAfter: null, ct);
        if (!text.StartsWith("RFB ", StringComparison.Ordinal)) return;
        f.Kind = EntryKind.Vnc;
        f.Confirmed = true;
        f.Product = "VNC " + text.Trim()[4..].TrimStart('0').Replace(".00", ".");
    }

    private static async Task TelnetAsync(Dialer dial, string host, ServiceFinding f, CancellationToken ct)
    {
        await using var s = await dial(host, f.Port, ct);
        var buf = new byte[512];
        var n = await ReadSomeAsync(s, buf, TimeSpan.FromSeconds(3), ct);
        if (n <= 0) return;
        var text = Encoding.ASCII.GetString(buf, 0, n);
        if (buf[0] == 0xFF || Regex.IsMatch(text, @"login|user\s*name|password|press return|User Access Verification", RegexOptions.IgnoreCase))
        {
            f.Kind = EntryKind.Telnet;
            f.Confirmed = true;
            f.Product = "Telnet";
        }
    }

    private static async Task WinRmAsync(Dialer dial, string host, ServiceFinding f, CancellationToken ct)
    {
        var (reply, cert) = await GetAsync(dial, host, f.Port, tls: false, "/wsman", null, ct, method: "POST");
        cert?.Dispose();
        if (reply is null) return;
        var server = reply.Header("server") ?? "";
        if (reply.Status is 401 or 405 or 411 or 415 || server.Contains("Microsoft-HTTPAPI", StringComparison.OrdinalIgnoreCase))
        {
            f.Kind = EntryKind.PowerShell;
            f.Confirmed = true;
            f.Product = "WinRM";
        }
    }

    // ── A port you added ───────────────────────────────────────────────────────────────────────────────────

    private static async Task AutoAsync(Dialer dial, string host, ServiceFinding f, ProbeExtras x, CancellationToken ct)
    {
        // Servers that speak first.
        await using (var s = await dial(host, f.Port, ct))
        {
            var buf = new byte[1024];
            var n = await ReadSomeAsync(s, buf, TimeSpan.FromMilliseconds(1500), ct);
            if (n > 0)
            {
                var text = Encoding.ASCII.GetString(buf, 0, n);
                if (ApplySshBanner(text, f, x)) return;
                if (text.StartsWith("RFB ", StringComparison.Ordinal)) { f.Kind = EntryKind.Vnc; f.Confirmed = true; f.Product = "VNC"; return; }
                if (buf[0] == 0xFF) { f.Kind = EntryKind.Telnet; f.Confirmed = true; f.Product = "Telnet"; return; }
                f.Product = text.Split('\n')[0].Trim() is { Length: > 0 } first ? first[..Math.Min(first.Length, 60)] : null;
                return;   // something else (FTP, SMTP…): open, not something we make entries for
            }
        }
        await HttpAsync(dial, host, f, x, tls: true, ct);
        if (f.Confirmed) return;
        await HttpAsync(dial, host, f, x, tls: false, ct);
        if (f.Confirmed) return;
        await RdpAsync(dial, host, f, x, ct);
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────────────────────

    public static async Task<X509Certificate2?> TlsCertificateAsync(Stream s, string host, CancellationToken ct)
    {
        X509Certificate2? cert = null;
        await using var ssl = new SslStream(s, leaveInnerStreamOpen: true);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(ReadTimeout);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                RemoteCertificateValidationCallback = (_, c, _, _) => { if (c is not null) cert = new X509Certificate2(c); return true; },
            }, t.Token);
        }
        catch (Exception ex) when (ex is System.Security.Authentication.AuthenticationException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { }
        return cert;
    }

    /// <summary>The certificate's DNS names: SAN entries first, then the CN. Wildcards and placeholders are left out.</summary>
    public static IEnumerable<string> CertificateNames(X509Certificate2 cert)
    {
        var names = new List<string>();
        foreach (var ext in cert.Extensions)
            if (ext is X509SubjectAlternativeNameExtension san)
                names.AddRange(san.EnumerateDnsNames());
        var cn = cert.GetNameInfo(X509NameType.SimpleName, false);
        if (!string.IsNullOrEmpty(cn)) names.Add(cn);
        // Fortinet and some vendors put a serial number or the product in the CN; those aren't host names.
        var issuer = cert.Issuer;
        if (Regex.IsMatch(issuer, @"Fortinet|FortiGate", RegexOptions.IgnoreCase)) return [];
        return names.Select(HostNames.Clean).OfType<string>()
            .Where(n => !Regex.IsMatch(n, @"^(FGT|FG|FWF)[0-9A-Z]{8,}$", RegexOptions.IgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<int> ReadSomeAsync(Stream s, byte[] buf, TimeSpan timeout, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        try { return await s.ReadAsync(buf, t.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return 0; }
    }

    private static async Task<byte[]> ReadExactlyUpToAsync(Stream s, int count, TimeSpan timeout, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        var buf = new byte[count];
        var got = 0;
        try
        {
            while (got < count)
            {
                var n = await s.ReadAsync(buf.AsMemory(got), t.Token);
                if (n <= 0) break;
                got += n;
                // TPKT length says how much the reply really is.
                if (got >= 4 && buf[0] == 0x03 && (buf[2] << 8 | buf[3]) is var len and >= 4 && got >= Math.Min(len, count)) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return buf[..got];
    }

    /// <summary>Reads text until the limit, the end of the stream, the timeout, or (with <paramref name="untilNewLineAfter"/>)
    /// the end of the line that starts with it.</summary>
    private static async Task<string> ReadTextAsync(Stream s, int limit, TimeSpan timeout, string? untilNewLineAfter, CancellationToken ct, string? stopAt = null)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        var buf = new byte[Math.Min(limit, 16384)];
        var sb = new StringBuilder();
        try
        {
            while (sb.Length < limit)
            {
                var n = await s.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, limit - sb.Length)), t.Token);
                if (n <= 0) break;
                sb.Append(Encoding.Latin1.GetString(buf, 0, n));
                var text = sb.ToString();
                if (untilNewLineAfter is not null && text.IndexOf(untilNewLineAfter, StringComparison.Ordinal) is >= 0 and var at && text.IndexOf('\n', at) > 0) break;
                if (stopAt is not null && text.Contains(stopAt, StringComparison.OrdinalIgnoreCase)) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (IOException) { }
        return sb.ToString();
    }
}
