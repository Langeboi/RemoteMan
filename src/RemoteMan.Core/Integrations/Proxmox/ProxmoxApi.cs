using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace RemoteMan.Core.Integrations.Proxmox;

public sealed class ProxmoxApiException(string message, Exception? inner = null, int? status = null) : Exception(message, inner)
{
    public int? Status { get; } = status;
}

/// <summary>The Proxmox reads the inventory needs: GET of an API path, answering the "data" part.</summary>
public interface IProxmoxApi
{
    /// <param name="path">E.g. "/cluster/resources" or "/nodes/pve1/qemu/101/config?current=1".</param>
    Task<JsonNode?> GetAsync(string path, CancellationToken ct = default);
}

/// <summary>
/// Read-only Proxmox VE API client. Signs in with a user and password (a ticket), or with an API token when the
/// user name has a token id in it (root@pam!netbox), the token secret then going in the password.
/// </summary>
public sealed class ProxmoxApiClient : IProxmoxApi, IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string _user;
    private readonly string _secret;
    private string? _ticket;

    /// <param name="host">Proxmox host name or address; <paramref name="port"/> 0 means 8006.</param>
    public ProxmoxApiClient(string host, int port, string user, string secret, bool ignoreCertificateErrors = true,
        Func<EndPoint>? connectVia = null, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ProxmoxApiException("The Proxmox entry has no host.");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(secret))
            throw new ProxmoxApiException("The Proxmox entry needs a user name and password, or an API token (user@realm!tokenid and its secret).");
        _base = new UriBuilder("https", host.Trim().Trim('[', ']'), port > 0 ? port : 8006, "/api2/json/").Uri;
        _user = user.Trim().Contains('@') ? user.Trim() : user.Trim() + "@pam";
        _secret = secret;
        _http = new HttpClient(handler ?? CreateHandler(ignoreCertificateErrors, connectVia)) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public bool UsesToken => _user.Contains('!');
    public string Host => _base.Host;

    private static SocketsHttpHandler CreateHandler(bool ignoreCert, Func<EndPoint>? connectVia)
    {
        var h = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
        };
        if (ignoreCert)
            h.SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true };
        if (connectVia is not null)
        {
            h.ConnectCallback = async (_, ct) =>
            {
                var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await s.ConnectAsync(connectVia(), ct); return new NetworkStream(s, ownsSocket: true); }
                catch { s.Dispose(); throw; }
            };
        }
        return h;
    }

    private async Task SignInAsync(CancellationToken ct)
    {
        using var resp = await SendRawAsync(() => new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "access/ticket"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = _user, ["password"] = _secret }),
        }, ct);
        if ((int)resp.StatusCode is 401 or 403) throw new ProxmoxApiException($"Proxmox rejected the login for {_user}.", status: (int)resp.StatusCode);
        if (!resp.IsSuccessStatusCode) throw new ProxmoxApiException($"Proxmox sign-in answered HTTP {(int)resp.StatusCode}.", status: (int)resp.StatusCode);
        var doc = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        _ticket = doc?["data"]?["ticket"]?.GetValue<string>() ?? throw new ProxmoxApiException("Proxmox returned no ticket.");
    }

    public async Task<JsonNode?> GetAsync(string path, CancellationToken ct = default)
    {
        if (!UsesToken && _ticket is null) await SignInAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            using var resp = await SendRawAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, path.TrimStart('/')));
                if (UsesToken) req.Headers.TryAddWithoutValidation("Authorization", $"PVEAPIToken={_user}={_secret}");
                else req.Headers.Add("Cookie", "PVEAuthCookie=" + _ticket);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return req;
            }, ct);
            var code = (int)resp.StatusCode;
            // A ticket lasts two hours: sign in again once when it has run out.
            if (code == 401 && !UsesToken && attempt == 0) { await SignInAsync(ct); continue; }
            if (code is 401 or 403)
                throw new ProxmoxApiException(UsesToken ? $"Proxmox refused the API token {_user}, or it lacks the rights for {path}."
                    : $"Proxmox refused {_user} for {path}. The user needs at least the PVEAuditor role.", status: code);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new ProxmoxApiException($"Proxmox answered HTTP {code} for {path}{(resp.ReasonPhrase is { Length: > 0 } r ? $": {r}" : "")}.", status: code);
            try { return JsonNode.Parse(text)?["data"]; }
            catch (System.Text.Json.JsonException ex) { throw new ProxmoxApiException($"Proxmox didn't answer {path} with JSON.", ex, code); }
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(Func<HttpRequestMessage> make, CancellationToken ct)
    {
        using var req = make();
        try { return await _http.SendAsync(req, ct); }
        catch (HttpRequestException ex) { throw new ProxmoxApiException($"Can't reach Proxmox at {_base.Host}: {ex.Message}", ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new ProxmoxApiException($"Proxmox at {_base.Host} didn't answer in time.", ex); }
    }

    public void Dispose() => _http.Dispose();
}
