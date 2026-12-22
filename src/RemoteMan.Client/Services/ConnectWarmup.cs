using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RemoteMan.App.Services;

/// <summary>
/// The first connection of a session used to pay for things that only happen once: loading the Remote Desktop
/// control's DLL from disk, the late-bound (dynamic) calls that drive it, and SSH.NET's algorithm tables. Once the
/// window is up and idle, this does that work on a background thread, so the first RDP or SSH tab opens as fast as
/// the tenth. Nothing here touches the network or creates a window; any failure is ignored.
/// </summary>
public static class ConnectWarmup
{
    private static int _started;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = Task.Run(() =>
        {
            // mstscax.dll (the RDP ActiveX control): mapped once, so creating the first control doesn't wait on disk.
            Try(() => NativeLibrary.TryLoad(System.IO.Path.Combine(Environment.SystemDirectory, "mstscax.dll"), out _));
            // The C# runtime binder behind RdpControl's dynamic calls: its first use loads and compiles a lot.
            Try(() => { dynamic d = new System.Text.StringBuilder("x"); _ = (int)d.Length; d.Append('y'); });
            // SSH.NET: key exchange, cipher, MAC and host key tables, built on the first connection.
            Try(() => _ = new Renci.SshNet.ConnectionInfo("localhost", "warmup", new Renci.SshNet.NoneAuthenticationMethod("warmup")));
            Try(() => RuntimeHelpers.RunClassConstructor(typeof(Renci.SshNet.SshClient).TypeHandle));
        });
    }

    private static void Try(Action a)
    {
        try { a(); } catch (Exception) { }
    }
}
