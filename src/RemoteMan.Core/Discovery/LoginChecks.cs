using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;

namespace RemoteMan.Core.Discovery;

/// <summary>Logs in to an SSH server and asks its name (SSH.NET lives in Protocols, so it is passed in).</summary>
public interface ISshLoginChecker
{
    /// <param name="host">Where SSH.NET connects: the device, or a loopback bridge to it through the gateway.</param>
    /// <param name="vendor">Vendor guessed from the banner, so a router gets its own "what's your name" command.</param>
    Task<LoginAttempt> CheckAsync(string host, int port, ScanCredential credential, string? vendor, CancellationToken ct);
}

/// <summary>
/// Login checks that need no session: RDP through Network Level Authentication (CredSSP stops right after the
/// server has checked the password, before any desktop starts or the password is handed over) and web pages behind
/// the browser's login pop-up (HTTP basic).
/// </summary>
public static class LoginChecks
{
    // ── RDP: CredSSP up to the server's verdict ────────────────────────────────────────────────────────────

    public static async Task<LoginAttempt> RdpAsync(Dialer dial, string host, int port, ScanCredential cred, CancellationToken ct)
    {
        if (!cred.HasPassword || string.IsNullOrEmpty(cred.UserName)) return new(LoginOutcome.NotTried, Note: "RDP needs a user name and password");
        var (user, domain) = SplitUser(cred.UserName!, cred.Domain);
        await using var raw = await dial(host, port, ct);
        await raw.WriteAsync(ServiceProbes.RdpConnectionRequest(0x0B), ct);
        var buf = new byte[19];
        var got = 0;
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            t.CancelAfter(ServiceProbes.ReadTimeout);
            while (got < 19 && await raw.ReadAsync(buf.AsMemory(got), t.Token) is > 0 and var n) got += n;
        }
        var selected = ServiceProbes.ParseRdpConfirm(buf.AsSpan(0, got), out _);
        if ((selected & 0x0A) == 0) return new(LoginOutcome.NotTried, Note: "the server doesn't use NLA, so the login is checked only when you connect");

        byte[]? publicKey = null;
        await using var ssl = new SslStream(raw, leaveInnerStreamOpen: true);
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            t.CancelAfter(ServiceProbes.ReadTimeout);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                RemoteCertificateValidationCallback = (_, c, _, _) => { publicKey = c?.GetPublicKey(); return true; },
            }, t.Token);
        }
        if (publicKey is null) return new(LoginOutcome.Failed, Note: "no certificate from the RDP server");

        using var ntlm = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
        {
            Package = "NTLM",
            Credential = new NetworkCredential(user, cred.Password, domain ?? ""),
            TargetName = "TERMSRV/" + host,
            RequiredProtectionLevel = ProtectionLevel.EncryptAndSign,
        });
        var negotiate = ntlm.GetOutgoingBlob(ReadOnlySpan<byte>.Empty, out var status);
        if (negotiate is null || status != NegotiateAuthenticationStatusCode.ContinueNeeded) return new(LoginOutcome.Failed, Note: $"NTLM: {status}");

        using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
        io.CancelAfter(TimeSpan.FromSeconds(10));
        await ssl.WriteAsync(TsRequest.Encode(new TsRequest(6, negotiate, null, null, null)), io.Token);
        var challenge = await TsRequest.ReadAsync(ssl, io.Token);
        if (challenge is null) return new(LoginOutcome.Failed, Note: "the RDP server ended the login");
        if (challenge.ErrorCode is { } early) return new(LoginOutcome.Rejected, Note: NtStatusText(early));
        if (challenge.NegoToken is null) return new(LoginOutcome.Failed, Note: "no NTLM challenge from the RDP server");

        var authenticate = ntlm.GetOutgoingBlob(challenge.NegoToken, out status);
        if (authenticate is null || status is not (NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded))
            return new(LoginOutcome.Failed, Note: $"NTLM: {status}");

        // pubKeyAuth binds the login to this TLS connection: version 5 and up hash the key with a nonce.
        byte[]? nonce = null;
        byte[] toSeal;
        if (challenge.Version >= 5)
        {
            nonce = RandomNumberGenerator.GetBytes(32);
            toSeal = SHA256.HashData([.. Encoding.ASCII.GetBytes("CredSSP Client-To-Server Binding Hash\0"), .. nonce, .. publicKey]);
        }
        else toSeal = publicKey;
        var sealedKey = new System.Buffers.ArrayBufferWriter<byte>();
        if (ntlm.Wrap(toSeal, sealedKey, requestEncryption: true, out _) != NegotiateAuthenticationStatusCode.Completed)
            return new(LoginOutcome.Failed, Note: "NTLM couldn't seal the key");

        await ssl.WriteAsync(TsRequest.Encode(new TsRequest(6, authenticate, sealedKey.WrittenSpan.ToArray(), null, nonce)), io.Token);
        TsRequest? verdict;
        try { verdict = await TsRequest.ReadAsync(ssl, io.Token); }
        catch (IOException) { verdict = null; }
        // Older servers just hang up on a wrong password; newer ones say why.
        if (verdict is null) return new(LoginOutcome.Rejected, Note: "the server hung up after the password (usually a wrong password)");
        if (verdict.ErrorCode is { } code) return new(code == 0 ? LoginOutcome.Accepted : LoginOutcome.Rejected, Note: NtStatusText(code));
        return verdict.PubKeyAuth is not null ? new(LoginOutcome.Accepted) : new(LoginOutcome.Failed, Note: "unexpected answer from the RDP server");
        // The connection is dropped here: no credentials are handed over and no session starts.
    }

    /// <summary>"CORP\ann" and "ann@corp.local" into user and domain.</summary>
    public static (string User, string? Domain) SplitUser(string userName, string? domain)
    {
        var bs = userName.IndexOf('\\');
        if (bs > 0) return (userName[(bs + 1)..], userName[..bs]);
        if (userName.Contains('@') && string.IsNullOrEmpty(domain)) return (userName, null);
        return (userName, string.IsNullOrEmpty(domain) ? null : domain);
    }

    public static string NtStatusText(uint code) => code switch
    {
        0 => "accepted",
        0xC000006D => "wrong user name or password",
        0xC000006A => "wrong password",
        0xC0000064 => "no such user",
        0xC000006E => "account restriction",
        0xC000006F => "not allowed at this time",
        0xC0000070 => "not allowed from this computer",
        0xC0000071 => "password expired",
        0xC0000072 => "account disabled",
        0xC0000193 => "account expired",
        0xC0000224 => "password must be changed",
        0xC0000234 => "account locked out",
        _ => $"refused (0x{code:X8})",
    };

    /// <summary>The CredSSP message (MS-CSSP TSRequest), with just the fields the check needs.</summary>
    public sealed record TsRequest(int Version, byte[]? NegoToken, byte[]? PubKeyAuth, uint? ErrorCode, byte[]? ClientNonce)
    {
        public static byte[] Encode(TsRequest r)
        {
            var w = new AsnWriter(AsnEncodingRules.DER);
            using (w.PushSequence())
            {
                using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true))) w.WriteInteger(r.Version);
                if (r.NegoToken is not null)
                {
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)))
                    using (w.PushSequence())
                    using (w.PushSequence())
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                        w.WriteOctetString(r.NegoToken);
                }
                if (r.PubKeyAuth is not null)
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 3, true))) w.WriteOctetString(r.PubKeyAuth);
                if (r.ErrorCode is { } e)
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 4, true))) w.WriteInteger(unchecked((int)e));
                if (r.ClientNonce is not null)
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 5, true))) w.WriteOctetString(r.ClientNonce);
            }
            return w.Encode();
        }

        public static TsRequest Decode(byte[] der)
        {
            var outer = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
            int version = 0;
            byte[]? token = null, pub = null, nonce = null;
            uint? error = null;
            while (outer.HasData)
            {
                var tag = outer.PeekTag();
                var inner = outer.ReadSequence(tag);
                switch (tag.TagValue)
                {
                    case 0: version = (int)inner.ReadInteger(); break;
                    case 1:
                        var list = inner.ReadSequence();
                        if (list.HasData)
                        {
                            var item = list.ReadSequence();
                            token = item.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadOctetString();
                        }
                        break;
                    case 3: pub = inner.ReadOctetString(); break;
                    case 4: error = unchecked((uint)(long)inner.ReadInteger()); break;
                    case 5: nonce = inner.ReadOctetString(); break;
                }
            }
            return new TsRequest(version, token, pub, error, nonce);
        }

        /// <summary>Reads one DER SEQUENCE from the stream; null when it ends first.</summary>
        public static async Task<TsRequest?> ReadAsync(Stream s, CancellationToken ct)
        {
            var head = new byte[2];
            if (!await FillAsync(s, head, ct)) return null;
            if (head[0] != 0x30) throw new IOException("Not a CredSSP message.");
            int len;
            var lenBytes = Array.Empty<byte>();
            if (head[1] < 0x80) len = head[1];
            else
            {
                var n = head[1] & 0x7F;
                if (n is 0 or > 3) throw new IOException("Bad CredSSP length.");
                lenBytes = new byte[n];
                if (!await FillAsync(s, lenBytes, ct)) return null;
                len = lenBytes.Aggregate(0, (a, b) => a << 8 | b);
            }
            if (len > 1 << 20) throw new IOException("CredSSP message too large.");
            var body = new byte[len];
            if (!await FillAsync(s, body, ct)) return null;
            return Decode([.. head, .. lenBytes, .. body]);
        }

        private static async Task<bool> FillAsync(Stream s, byte[] buf, CancellationToken ct)
        {
            var got = 0;
            while (got < buf.Length)
            {
                int n;
                try { n = await s.ReadAsync(buf.AsMemory(got), ct); }
                catch (IOException) { return false; }
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }
    }

    // ── Web pages with the browser's login pop-up ──────────────────────────────────────────────────────────

    public static async Task<LoginAttempt> HttpBasicAsync(Dialer dial, string host, int port, bool tls, ScanCredential cred, CancellationToken ct)
    {
        if (!cred.HasPassword || string.IsNullOrEmpty(cred.UserName)) return new(LoginOutcome.NotTried);
        var user = cred.Domain is { Length: > 0 } d && !cred.UserName!.Contains('\\') ? $"{d}\\{cred.UserName}" : cred.UserName!;
        var auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{cred.Password}"));
        var (reply, cert) = await ServiceProbes.GetAsync(dial, host, port, tls, "/", auth, ct);
        cert?.Dispose();
        if (reply is null) return new(LoginOutcome.Failed);
        return reply.Status == 401 || reply.Status == 403 ? new(LoginOutcome.Rejected) : new(LoginOutcome.Accepted);
    }
}
