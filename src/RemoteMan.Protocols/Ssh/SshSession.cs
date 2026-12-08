using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using RemoteMan.Core.Model;

namespace RemoteMan.Protocols.Ssh;

/// <summary>One jump host (ProxyJump) on the way to the target: its hosts in fallback order and its own login.</summary>
public sealed record SshHop(string Name, IReadOnlyList<HostEndpoint> Endpoints, ResolvedCredential Credential, SshSettings Settings);

/// <summary>
/// One interactive SSH shell. SSH.NET covers old and new servers out of the box:
/// key exchange from mlkem768x25519 / sntrup761 (post-quantum) and curve25519 / ECDH down to
/// DH group14-sha1 and group1-sha1; ed25519 / ECDSA / rsa-sha2 / ssh-rsa host keys and OpenSSH
/// certificates; AES-GCM / ChaCha20 / AES-CTR / AES-CBC / 3DES ciphers; password,
/// keyboard-interactive and public key auth (OpenSSH, PKCS#1/#8 PEM and PuTTY .ppk keys).
/// Legacy algorithms are removed from the offer when the entry disables them.
/// </summary>
public sealed class SshSession : RemoteMan.Protocols.Terminal.ITerminalChannel
{
    private static readonly string[] LegacyKex = ["diffie-hellman-group1-sha1", "diffie-hellman-group-exchange-sha1", "diffie-hellman-group14-sha1"];
    private static readonly string[] LegacyCiphers = ["3des-cbc", "aes128-cbc", "aes192-cbc", "aes256-cbc", "blowfish-cbc", "twofish-cbc", "cast128-cbc", "arcfour", "arcfour128", "arcfour256"];
    private static readonly string[] LegacyMacs = ["hmac-sha1", "hmac-sha1-etm@openssh.com", "hmac-md5", "hmac-md5-96", "hmac-sha1-96"];
    private static readonly string[] LegacyHostKeys = ["ssh-rsa", "ssh-rsa-cert-v01@openssh.com", "ssh-dss"];

    private SshClient? _client;
    private ShellStream? _shell;
    private ConnectionInfo? _info;
    private readonly List<SshClient> _jumps = new();
    private readonly List<ForwardedPortLocal> _tunnels = new();

    public event Action<string>? Output;
    public event Action<string>? Info;
    public event Action<Exception?>? Closed;

    public string? NegotiatedSummary { get; private set; }

    public Task ConnectAsync(HostEndpoint endpoint, ResolvedCredential cred, SshSettings settings, KnownHosts knownHosts,
        uint cols, uint rows, CancellationToken ct = default) =>
        ConnectAsync([endpoint], [], cred, settings, knownHosts, cols, rows, ct);

    /// <summary>
    /// Connects to the first target endpoint that answers. With jump hosts, each hop is reached
    /// through a local forward on the hop before it (ProxyJump), and every hop has its own login,
    /// host key check and fallback hosts.
    /// </summary>
    public Task ConnectAsync(IReadOnlyList<HostEndpoint> endpoints, IReadOnlyList<SshHop> jumps, ResolvedCredential cred, SshSettings settings,
        KnownHosts knownHosts, uint cols, uint rows, CancellationToken ct = default) =>
        ConnectAsync(endpoints, jumps, cred, settings, knownHosts, () => Task.FromResult((cols, rows)), ct);

    /// <summary>
    /// As above, with the terminal size asked for only once the server has let us in. The slow part (TCP, key
    /// exchange, login, every jump host) runs while the terminal itself is still loading; the shell opens when both
    /// are ready, so a new tab doesn't pay for the two one after the other.
    /// </summary>
    public async Task ConnectAsync(IReadOnlyList<HostEndpoint> endpoints, IReadOnlyList<SshHop> jumps, ResolvedCredential cred, SshSettings settings,
        KnownHosts knownHosts, Func<Task<(uint Cols, uint Rows)>> size, CancellationToken ct = default)
    {
        SshClient? via = null;
        foreach (var hop in jumps)
        {
            Info?.Invoke($"Jump host {hop.Name}…");
            var (jc, jep, _) = await ConnectHopAsync(via, hop.Endpoints, hop.Credential, hop.Settings, knownHosts, ct);
            _jumps.Add(jc);
            Info?.Invoke($"Via {hop.Name} ({jep}).");
            via = jc;
        }

        var (client, ep, info) = await ConnectHopAsync(via, endpoints, cred, settings, knownHosts, ct);
        _client = client;
        _info = info;
        ConnectedEndpoint = ep;
        _client.ErrorOccurred += (_, e) => Closed?.Invoke(e.Exception);
        NegotiatedSummary = $"{_client.ConnectionInfo.CurrentKeyExchangeAlgorithm} / {_client.ConnectionInfo.CurrentServerEncryption} / {_client.ConnectionInfo.CurrentHostKeyAlgorithm}";

        var (cols, rows) = await size();
        ct.ThrowIfCancellationRequested();

        _shell = _client.CreateShellStream(settings.TerminalType ?? "xterm-256color", cols, rows, 0, 0, 64 * 1024);
        // One decoder for the whole stream, so a character split over two packets still comes out right.
        var decoder = RemoteMan.Protocols.Terminal.TerminalEncoding.For(settings.Encoding).GetDecoder();
        _shell.DataReceived += (_, e) =>
        {
            var chars = new char[decoder.GetCharCount(e.Data, 0, e.Data.Length)];
            var n = decoder.GetChars(e.Data, 0, e.Data.Length, chars, 0);
            if (n > 0) Output?.Invoke(new string(chars, 0, n));
        };
        _shell.Closed += (_, _) => Closed?.Invoke(null);

        StartForwards(settings.Forwards);
        if (!string.IsNullOrWhiteSpace(settings.StartupCommand)) Send(settings.StartupCommand + "\n");
    }

    private readonly List<ForwardedPort> _forwards = new();

    /// <summary>What's forwarded right now, for the tab's status line.</summary>
    public IReadOnlyList<string> ActiveForwards => _forwards.Where(f => f.IsStarted).Select(Describe).ToList();

    private static string Describe(ForwardedPort f) => f switch
    {
        ForwardedPortLocal l => $"{l.BoundHost}:{l.BoundPort} → {l.Host}:{l.Port}",
        ForwardedPortRemote r => $"server {r.BoundHost}:{r.BoundPort} → {r.Host}:{r.Port}",
        ForwardedPortDynamic d => $"SOCKS {d.BoundHost}:{d.BoundPort}",
        _ => f.ToString() ?? "",
    };

    private void StartForwards(IEnumerable<PortForward>? forwards)
    {
        if (_client is null || forwards is null) return;
        foreach (var f in forwards.Where(f => f.Enabled))
        {
            try
            {
                var listen = string.IsNullOrWhiteSpace(f.ListenHost) ? (f.Kind == ForwardKind.Remote ? "localhost" : "127.0.0.1") : f.ListenHost.Trim();
                ForwardedPort port = f.Kind switch
                {
                    ForwardKind.Dynamic => new ForwardedPortDynamic(listen, (uint)f.ListenPort),
                    ForwardKind.Remote => new ForwardedPortRemote(listen, (uint)f.ListenPort, f.DestHost ?? "localhost", (uint)f.DestPort),
                    _ => new ForwardedPortLocal(listen, (uint)f.ListenPort, f.DestHost ?? "localhost", (uint)f.DestPort),
                };
                port.Exception += (_, e) => Info?.Invoke($"Forward {f}: {e.Exception.Message}");
                _client.AddForwardedPort(port);
                port.Start();
                _forwards.Add(port);
                Info?.Invoke($"Forwarding {Describe(port)}");
            }
            catch (Exception ex) { Info?.Invoke($"Forward {f} didn't start: {ex.Message}"); }
        }
    }

    /// <summary>The endpoint the shell actually reached (the real host, also when tunnelled).</summary>
    public HostEndpoint? ConnectedEndpoint { get; private set; }
    /// <summary>The real host when the target endpoint is a local tunnel (RemoteMan gateway): host keys are
    /// checked and saved under this name instead of 127.0.0.1:(random port).</summary>
    public HostEndpoint? KnownHostAs { get; set; }

    private async Task<(SshClient Client, HostEndpoint Endpoint, ConnectionInfo Info)> ConnectHopAsync(SshClient? via,
        IReadOnlyList<HostEndpoint> endpoints, ResolvedCredential cred, SshSettings settings, KnownHosts knownHosts, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var raw in endpoints.Where(e => !string.IsNullOrWhiteSpace(e.Host)))
        {
            var ep = raw.Port > 0 ? raw : raw with { Port = 22 };
            var dial = ep;
            ForwardedPortLocal? fwd = null;
            if (via is not null)
            {
                // Listen on a free loopback port and carry it over the previous hop (direct-tcpip).
                fwd = new ForwardedPortLocal("127.0.0.1", 0, ep.Host, (uint)ep.Port);
                via.AddForwardedPort(fwd);
                fwd.Start();
                dial = new HostEndpoint("127.0.0.1", (int)fwd.BoundPort);
            }
            var info = BuildConnectionInfo(dial, cred, settings);
            var client = new SshClient(info);
            if (settings.KeepAliveSeconds > 0) client.KeepAliveInterval = TimeSpan.FromSeconds(settings.KeepAliveSeconds);
            // Host keys are checked against the real host name, not the loopback forward.
            var keyAs = via is null && KnownHostAs is { } k ? k : ep;
            client.HostKeyReceived += (_, e) =>
            {
                switch (knownHosts.Check(keyAs.Host, keyAs.Port, e.HostKeyName, e.FingerPrintSHA256))
                {
                    case HostKeyVerdict.New:
                        Info?.Invoke($"Host key {e.HostKeyName} SHA256:{e.FingerPrintSHA256} for {keyAs} accepted automatically (first use, saved).");
                        e.CanTrust = settings.AutoAcceptHostKey;
                        break;
                    case HostKeyVerdict.Changed:
                        Info?.Invoke($"WARNING: host key for {keyAs} changed, now {e.HostKeyName} SHA256:{e.FingerPrintSHA256}.");
                        e.CanTrust = settings.AutoAcceptHostKey;
                        break;
                    default:
                        e.CanTrust = true;
                        break;
                }
            };
            try
            {
                await client.ConnectAsync(ct);
                if (fwd is not null) _tunnels.Add(fwd);
                return (client, ep, info);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
                client.Dispose();
                if (fwd is not null) { fwd.Stop(); via!.RemoveForwardedPort(fwd); fwd.Dispose(); }
                if (endpoints.Count > 1) Info?.Invoke($"{ep}: {ex.Message}");
            }
        }
        throw new SshConnectionException(last is null ? "No host to connect to." : $"No host answered: {last.Message}");
    }

    /// <summary>Login methods and algorithm offer for an entry; shared by the shell, SFTP and port tunnels.</summary>
    public static ConnectionInfo BuildConnectionInfo(HostEndpoint endpoint, ResolvedCredential cred, SshSettings settings)
    {
        var user = cred.UserName ?? Environment.UserName;
        var byName = new Dictionary<string, List<AuthenticationMethod>>();
        void Add(string name, AuthenticationMethod m) { if (!byName.TryGetValue(name, out var l)) byName[name] = l = new(); l.Add(m); }

        if (!string.IsNullOrEmpty(cred.PrivateKey))
        {
            using var keyStream = new MemoryStream(Encoding.UTF8.GetBytes(cred.PrivateKey));
            var key = string.IsNullOrEmpty(cred.Passphrase) ? new PrivateKeyFile(keyStream) : new PrivateKeyFile(keyStream, cred.Passphrase);
            Add("publickey", new PrivateKeyAuthenticationMethod(user, key));
        }
        if (cred.Password is { } pw)
            Add("password", new PasswordAuthenticationMethod(user, pw));
        if (cred.Password is not null || cred.TotpCode is not null)
        {
            // Many network devices and PAM setups only offer keyboard-interactive. A prompt that asks
            // for a code (Google Authenticator PAM, Duo, FortiToken) gets the credential's 2FA code.
            var kbd = new KeyboardInteractiveAuthenticationMethod(user);
            kbd.AuthenticationPrompt += (_, e) =>
            {
                foreach (var p in e.Prompts)
                    p.Response = LooksLikeCodePrompt(p.Request) && cred.TotpCode is { } code ? code : cred.Password ?? "";
            };
            Add("keyboard-interactive", kbd);
        }

        var order = (settings.AuthOrder ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Concat(["publickey", "password", "keyboard-interactive"]).Distinct();
        var methods = order.Where(byName.ContainsKey).SelectMany(n => byName[n]).ToList();
        if (methods.Count == 0) methods.Add(new NoneAuthenticationMethod(user));

        var info = new ConnectionInfo(endpoint.Host, endpoint.Port, user, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        if (!settings.AllowLegacyAlgorithms)
        {
            foreach (var k in LegacyKex) info.KeyExchangeAlgorithms.Remove(k);
            foreach (var c in LegacyCiphers) info.Encryptions.Remove(c);
            foreach (var m in LegacyMacs) info.HmacAlgorithms.Remove(m);
            foreach (var h in LegacyHostKeys) info.HostKeyAlgorithms.Remove(h);
        }
        Restrict(info.KeyExchangeAlgorithms, settings.KexAlgorithms);
        Restrict(info.Encryptions, settings.Ciphers);
        Restrict(info.HostKeyAlgorithms, settings.HostKeyAlgorithms);
        info.Encoding = RemoteMan.Protocols.Terminal.TerminalEncoding.For(settings.Encoding);
        return info;
    }

    /// <summary>"Verification code:", "Enter OTP", "Token:" and the like.</summary>
    public static bool LooksLikeCodePrompt(string? prompt) =>
        prompt is not null && System.Text.RegularExpressions.Regex.IsMatch(prompt, @"code|otp|token|one[- ]time|verification|authenticator|2fa|two[- ]factor", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        && !System.Text.RegularExpressions.Regex.IsMatch(prompt, @"pass(word|phrase)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>"Only these, in this order" for one algorithm list. Names this SSH library doesn't know are skipped;
    /// if none is known the list is left as it was, so a typo doesn't lock you out.</summary>
    private static void Restrict<T>(IDictionary<string, T> algos, string? wanted)
    {
        var names = (wanted ?? "").Split(',', ';', ' ', '\n').Select(x => x.Trim()).Where(x => x.Length > 0 && algos.ContainsKey(x)).Distinct().ToList();
        if (names.Count == 0) return;
        var keep = names.Select(n => (n, algos[n])).ToList();
        algos.Clear();
        foreach (var (n, v) in keep) algos.Add(n, v);
    }

    /// <summary>
    /// Opens an SFTP channel on a second connection with the same login and algorithms, so file
    /// transfers never stall the terminal. The host key was already verified by the shell.
    /// </summary>
    public async Task<SftpBrowser> OpenSftpAsync(CancellationToken ct = default)
    {
        if (_info is null || _client is not { IsConnected: true }) throw new InvalidOperationException("SSH session is not connected.");
        var sftp = new SftpClient(_info) { OperationTimeout = TimeSpan.FromSeconds(30) };
        sftp.HostKeyReceived += (_, e) => e.CanTrust = true;
        await sftp.ConnectAsync(ct);
        return new SftpBrowser(sftp);
    }

    public void Send(string data)
    {
        if (_shell is null) return;
        _shell.Write(data);
        _shell.Flush();
    }

    public void Resize(uint cols, uint rows) => _shell?.ChangeWindowSize(cols, rows, 0, 0);

    public void Dispose()
    {
        foreach (var f in _forwards) { try { f.Stop(); } catch (Exception) { } f.Dispose(); }
        _forwards.Clear();
        _shell?.Dispose();
        if (_client is { IsConnected: true }) _client.Disconnect();
        _client?.Dispose();
        // Tear down jump hosts last hop first.
        foreach (var t in _tunnels) { try { t.Stop(); } catch (ObjectDisposedException) { } t.Dispose(); }
        for (var i = _jumps.Count - 1; i >= 0; i--)
        {
            if (_jumps[i].IsConnected) _jumps[i].Disconnect();
            _jumps[i].Dispose();
        }
        _tunnels.Clear();
        _jumps.Clear();
    }
}
