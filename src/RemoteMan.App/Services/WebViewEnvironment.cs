using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace RemoteMan.App.Services;

/// <summary>
/// One shared WebView2 environment for every terminal and web tab: the browser process
/// starts once, so each new tab opens in tens of milliseconds instead of seconds.
/// Web entries set to "Use my Windows login" get their own environment that is allowed to
/// answer Kerberos/NTLM (Negotiate) challenges, but only from that entry's hosts.
/// </summary>
public static class WebViewEnvironment
{
    private static Task<CoreWebView2Environment>? _env;
    private static readonly Dictionary<string, Task<CoreWebView2Environment>> Sso = new();

    /// <summary>
    /// Browser switches for terminal and web tabs. With vivid colours on, Chromium skips colour
    /// management and sends sRGB straight to the screen, like most native apps (RDM's terminal included).
    /// On wide-gamut or calibrated monitors that is what makes colours look saturated instead of washed out.
    /// Read once: the browser process keeps its switches until RemoteMan restarts.
    /// </summary>
    private static readonly Lazy<string> Args = new(() =>
    {
        var vivid = true;
        try { vivid = AppSettings.Load().VividColors; } catch (Exception) { }
        return "--disable-features=msSmartScreenProtection" + (vivid ? " --force-color-profile=srgb" : "");
    });

    public static Task<CoreWebView2Environment> GetAsync() =>
        _env ??= CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewData,
            new CoreWebView2EnvironmentOptions(Args.Value));

    private static readonly Dictionary<string, Task<CoreWebView2Environment>> Proxied = new();
    private static readonly Dictionary<string, int> ProxiedFolderPort = new();

    /// <summary>
    /// For tabs on a gateway site: the browser sends everything through the site's web proxy on 127.0.0.1, so
    /// internal names (and redirects to them, such as an SSO server) resolve at the site. Its own cookies and
    /// cache, kept per site; with <paramref name="ssoHosts"/>, also allowed to answer Windows login challenges there.
    /// </summary>
    public static Task<CoreWebView2Environment> GetProxiedAsync(string site, int port, IEnumerable<string>? ssoHosts)
    {
        var list = ssoHosts is null ? "" : string.Join(",", ssoHosts.Select(h => h.ToLowerInvariant()).Distinct().OrderBy(h => h));
        var key = $"{site.ToLowerInvariant()}|{port}|{list}";
        lock (Proxied)
        {
            if (Proxied.TryGetValue(key, out var env)) return env;
            var folder = Path.Combine(AppPaths.WebViewData + "-gw", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site.ToLowerInvariant() + "|" + list)))[..12]);
            // One browser process per folder takes one set of switches: if the proxy moved (the gateway was set up
            // again), the new one gets a folder of its own until RemoteMan restarts.
            if (ProxiedFolderPort.TryGetValue(folder, out var used) && used != port) folder += "-" + port;
            ProxiedFolderPort[folder] = port;
            var args = $"{Args.Value} --proxy-server=\"http://127.0.0.1:{port}\"" + (list.Length > 0 ? $" --auth-server-allowlist=\"{list}\"" : "");
            var options = new CoreWebView2EnvironmentOptions(args) { AllowSingleSignOnUsingOSPrimaryAccount = list.Length > 0 };
            return Proxied[key] = CoreWebView2Environment.CreateAsync(null, folder, options);
        }
    }

    public static Task<CoreWebView2Environment> GetSsoAsync(IEnumerable<string> hosts)
    {
        var list = string.Join(",", hosts.Select(h => h.ToLowerInvariant()).Distinct().OrderBy(h => h));
        lock (Sso)
        {
            if (Sso.TryGetValue(list, out var env)) return env;
            var folder = Path.Combine(AppPaths.WebViewData + "-sso", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(list)))[..12]);
            var options = new CoreWebView2EnvironmentOptions(
                $"{Args.Value} --auth-server-allowlist=\"{list}\"")
            {
                AllowSingleSignOnUsingOSPrimaryAccount = true, // Entra ID / Microsoft account sites
            };
            return Sso[list] = CoreWebView2Environment.CreateAsync(null, folder, options);
        }
    }
}
