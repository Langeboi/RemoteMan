using System.Net;
using System.Net.Sockets;

namespace RemoteMan.Core.Discovery;

/// <summary>
/// 127.0.0.1:(random) that hands each connection to <see cref="Dialer"/>: lets a library that only dials
/// host:port itself (SSH.NET) reach a device through the gateway. Closed when disposed.
/// </summary>
public sealed class LoopbackBridge : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public LoopbackBridge(Dialer dial, string host, int port)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(() => AcceptAsync(dial, host, port));
    }

    public int Port { get; }

    private async Task AcceptAsync(Dialer dial, string host, int port)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient local;
            try { local = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                using (local)
                {
                    try
                    {
                        await using var remote = await dial(host, port, _cts.Token);
                        var ls = local.GetStream();
                        using var done = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        var up = ls.CopyToAsync(remote, done.Token);
                        var down = remote.CopyToAsync(ls, done.Token);
                        await Task.WhenAny(up, down);
                        done.Cancel();
                    }
                    catch (Exception) { }
                }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
