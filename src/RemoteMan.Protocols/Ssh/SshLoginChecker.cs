using System.Text.RegularExpressions;
using RemoteMan.Core.Discovery;
using RemoteMan.Core.Model;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteMan.Protocols.Ssh;

/// <summary>
/// For the network scan: logs in with one credential (every algorithm, old and new, like a normal session), asks the
/// device its name with the command that fits it, and disconnects. Host keys aren't saved: nothing is trusted yet.
/// </summary>
public sealed class SshLoginChecker : ISshLoginChecker
{
    public async Task<LoginAttempt> CheckAsync(string host, int port, ScanCredential credential, string? vendor, CancellationToken ct)
    {
        var cred = new ResolvedCredential(credential.UserName, credential.Domain, credential.Password, credential.PrivateKey, credential.Passphrase);
        ConnectionInfo info;
        try { info = SshSession.BuildConnectionInfo(new HostEndpoint(host, port), cred, new SshSettings { AllowLegacyAlgorithms = true }); }
        catch (Exception ex) when (ex is SshException or ArgumentException or InvalidOperationException)
        {
            return new LoginAttempt(LoginOutcome.NotTried, Note: "the key couldn't be read");
        }
        info.Timeout = TimeSpan.FromSeconds(10);
        using var client = new SshClient(info);
        try
        {
            await client.ConnectAsync(ct);
        }
        catch (SshAuthenticationException) { return new LoginAttempt(LoginOutcome.Rejected); }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or TimeoutException or SshOperationTimeoutException or ProxyException
                                       || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new LoginAttempt(LoginOutcome.Failed, Note: ex.Message);
        }

        try
        {
            var (name, os) = await Task.Run(() => AskName(client, vendor), ct).WaitAsync(TimeSpan.FromSeconds(12), ct);
            return new LoginAttempt(LoginOutcome.Accepted, name, os);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new LoginAttempt(LoginOutcome.Accepted);   // logged in; the name stays what the scan found
        }
        finally
        {
            try { client.Disconnect(); } catch { }
        }
    }

    private static (string? Name, string? Os) AskName(SshClient client, string? vendor)
    {
        string Run(string command)
        {
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(8);
            return cmd.Execute() ?? "";
        }

        switch (vendor)
        {
            case "mikrotik":
                return (FirstWord(Run(":put [/system identity get name]")), "MikroTik RouterOS");
            case "fortigate":
                var status = Run("get system status");
                var host = Regex.Match(status, @"^Hostname:\s*(\S+)", RegexOptions.Multiline).Groups[1].Value;
                var ver = Regex.Match(status, @"^Version:\s*(.+)$", RegexOptions.Multiline).Groups[1].Value.Trim();
                return (host.Length > 0 ? host : null, ver.Length > 0 ? ver : "FortiOS");
            case "windows":
                return (FirstWord(Run("hostname")), "Windows");
            case "cisco":
                return (null, null);   // IOS rarely runs exec requests; the scan's other names stand
        }
        var text = Run("hostname; cat /etc/os-release 2>/dev/null | grep '^PRETTY_NAME='");
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = lines.Length > 0 ? FirstWord(lines[0]) : null;
        var pretty = lines.Select(l => Regex.Match(l, "^PRETTY_NAME=\"?([^\"]+)\"?")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        return (name, pretty);
    }

    /// <summary>A plain host name, or null for anything else (an error message, a prompt).</summary>
    private static string? FirstWord(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return line is not null && Regex.IsMatch(line, @"^[A-Za-z0-9_][A-Za-z0-9_.\-]{0,252}$") ? line : null;
    }
}
