using System.Net;
using RemoteMan.Core.Integrations.NetBox;
using RemoteMan.Core.Model;
using RemoteMan.Core.Networking;
using RemoteMan.Core.Security;
using RemoteMan.Core.Storage;
using RemoteMan.Protocols.Ssh;

namespace RemoteMan.App.Services;

/// <summary>Makes a NetBox client from the settings, through the jump host entry when one is set, else through the gateway when off-site.</summary>
public static class NetBoxConnector
{
    public static async Task<NetBoxClient> ConnectAsync(NetBoxConfig cfg, string token, EntryStore? store, ISecretProtector? protector,
        CancellationToken ct = default)
    {
        var api = NetBoxClient.BaseUri(cfg.Url);
        SshTunnel? tunnel = null;
        Func<EndPoint>? via;
        if (cfg.JumpHostEntryId is { } jumpId)
        {
            var jump = store?.Get(jumpId)
                ?? throw new NetBoxApiException("The jump host entry for NetBox no longer exists. Pick another one in NetBox settings.");
            if (jump.Kind != EntryKind.Ssh) throw new NetBoxApiException($"{jump.Name} isn't an SSH entry, so it can't be a jump host.");
            var resolved = await new EndpointResolver().ResolveAsync(jump, ct);
            if (!resolved.Success)
                throw new NetBoxApiException($"Jump host {jump.Name} doesn't answer ({string.Join("; ", resolved.Attempts.Select(a => $"{a.Endpoint} {a.Error}"))}).");
            var cred = protector is null ? new RemoteMan.Protocols.ResolvedCredential(null, null, null, null, null) : Secrets.Resolve(jump, store!, protector);
            try
            {
                tunnel = await SshTunnel.OpenAsync(resolved.Endpoint!, cred, jump.Ssh ?? new SshSettings(), new KnownHosts(AppPaths.KnownHosts),
                    api.Host, api.Port, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new NetBoxApiException($"Jump host {jump.Name}: {ex.Message}", ex);
            }
            var local = tunnel.LocalEndPoint;
            via = () => local;
        }
        else
        {
            // Off-site with a gateway: the API goes through it like the database and entries do.
            via = GatewayService.Instance.ViaFor(api.Host, api.Port);
        }
        return new NetBoxClient(cfg.Url, token, cfg.IgnoreCertificateErrors, via, attached: tunnel);
    }
}
