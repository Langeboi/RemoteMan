using System.Diagnostics;
using System.Text;
using RemoteMan.Core.Model;
using RemoteMan.Protocols.Rdp;

namespace RemoteMan.Protocols.Linux;

/// <summary>
/// RDP on Linux through FreeRDP 3 (xfreerdp3), docked into the tab with /parent-window. The mstscax settings map onto
/// FreeRDP switches one to one where FreeRDP has them; passwords never go on the command line (visible in /proc), they
/// are typed into FreeRDP's own prompts on stdin (/from-stdin).
/// </summary>
public static class FreeRdp
{
    /// <summary>Client binaries, newest first. Debian/Ubuntu: freerdp3-x11; Arch: freerdp.</summary>
    public static string? FindClient() => LinuxTools.Find("xfreerdp3", "xfreerdp");

    public static bool IsInstalled => FindClient() is not null;

    /// <summary>The switches for one connection. <paramref name="parentWindow"/> is the X11 window to dock into (0 = own window).</summary>
    public static List<string> BuildArguments(HostEndpoint endpoint, ResolvedCredential cred, RdpSettings s, RdpConnectOptions? o = null,
        ulong parentWindow = 0, int width = 0, int height = 0, string? transferFolder = null)
    {
        o ??= new RdpConnectOptions();
        var a = new List<string>
        {
            "/v:" + (endpoint.Port > 0 && endpoint.Port != 3389 ? $"{endpoint.Host}:{endpoint.Port}" : endpoint.Host),
        };
        // The user name and domain go on the command line (an empty domain too, so FreeRDP doesn't ask for it);
        // passwords never do: FreeRdpSession writes them to FreeRDP's stdin, in the order it reads them.
        if (cred.UserName is { Length: > 0 } user)
        {
            a.Add("/u:" + user);
            a.Add("/d:" + (cred.Domain ?? s.Domain ?? ""));
        }
        a.Add("/from-stdin:force");

        // No certificate prompts, like the Windows client with AuthenticationLevel 0. Otherwise trust on first use.
        a.Add(s.IgnoreCertificateErrors ? "/cert:ignore" : "/cert:tofu");

        if (o.FullScreen) a.Add("+f");
        else if (parentWindow != 0) a.Add("/parent-window:" + parentWindow);

        if (s.Monitors == RdpMonitors.All) a.Add("+multimon");
        else if (s.Monitors == RdpMonitors.Selected && s.SelectedMonitors is { Length: > 0 } mons) a.Add("/monitors:" + mons.Replace(" ", ""));

        if (s.DesktopWidth > 0 && s.DesktopHeight > 0) a.Add($"/size:{s.DesktopWidth}x{s.DesktopHeight}");
        else
        {
            if (width >= 200 && height >= 200) a.Add($"/size:{width}x{height}");
            a.Add("+dynamic-resolution");
        }
        if (s.SmartSizing && s.DesktopWidth > 0) a.Add("/smart-sizing");
        if (s.ScalePercent is >= 100 and <= 500)
        {
            a.Add("/scale-desktop:" + s.ScalePercent);
            a.Add("/scale:" + (s.ScalePercent >= 175 ? 180 : s.ScalePercent >= 125 ? 140 : 100));
        }
        a.Add("/bpp:" + (s.ColorDepth is 15 or 16 or 24 or 32 ? s.ColorDepth : 32));

        // Graphics pipeline (RDP 8+, H.264 when the server offers it), like the Windows client's auto-detect.
        a.Add("/network:" + s.Speed switch { RdpSpeed.Lan => "lan", RdpSpeed.Broadband => "broadband-high", RdpSpeed.Slow => "modem", _ => "auto" });
        if (s.Speed != RdpSpeed.Slow) a.Add("/gfx");
                if (s.Speed is RdpSpeed.Slow) { a.Add("-wallpaper"); a.Add("-themes"); a.Add("-menu-anims"); }

        a.Add(s.RedirectClipboard ? "/clipboard:files-to:all" : "-clipboard");
        if (s.RedirectPrinters) a.Add("/printer");
        if (s.RedirectDrives)
        {
            // Windows drive letters mean nothing here: a list of folders is shared by name, else the home folder.
            var folders = (s.Drives ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(Directory.Exists).ToList();
            if (folders.Count == 0) a.Add("/drive:home," + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            foreach (var f in folders) a.Add($"/drive:{DriveName(f)},{f}");
        }
        // Files dropped on the tab land here and show up as \\tsclient\RemoteMan in the session.
        if (transferFolder is { Length: > 0 }) a.Add("/drive:RemoteMan," + transferFolder);

        switch (s.Audio)
        {
            case RdpAudio.Local: a.Add("/sound"); break;
            case RdpAudio.Remote: a.Add("/audio-mode:1"); break;
            case RdpAudio.Off: a.Add("/audio-mode:2"); break;
        }
        if (s.Microphone) a.Add("/microphone");
        if (s.AdminSession) a.Add("+admin");

        // In a tab, keys like Alt+Tab stay with the desktop unless the entry wants them remote.
        var remoteKeys = s.WindowsKeys == RdpKeys.Remote || (s.WindowsKeys == RdpKeys.FullScreenOnly && (o.FullScreen || o.OwnFullScreenWindow));
        if (!remoteKeys) a.Add("-grab-keyboard");

        if (o.AutoReconnect) { a.Add("+auto-reconnect"); a.Add("/auto-reconnect-max-retries:20"); }

        if (s.UseRdGateway && s.GatewayHost is { Length: > 0 } gw)
        {
            var g = new StringBuilder("/gateway:g:").Append(gw);
            if (o.GatewayCredential is { UserName: { Length: > 0 } gu } gc)
            {
                g.Append(",u:").Append(gu).Append(",d:").Append(gc.Domain ?? "");
            }
            g.Append(",usage-method:").Append(s.GatewayBypassLocal ? "detect" : "direct");
            a.Add(g.ToString());
        }

        a.Add("/t:" + (o.Title ?? endpoint.Host));
        a.Add("/log-level:WARN");
        return a;
    }

    private static string DriveName(string folder)
    {
        var n = new string(Path.GetFileName(folder.TrimEnd('/')).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        return n.Length > 0 ? n : "share";
    }

    /// <summary>What the exit code of xfreerdp means, in the words the Windows client would use (null for a normal end).</summary>
    public static string? DescribeExit(int code) => code switch
    {
        0 or 1 or 2 or 11 or 12 => null,  // success, disconnect, logoff, user closed, by-user
        3 => "The session was idle too long and the server ended it.",
        4 => "The logon timed out.",
        5 => "Someone else connected to this session.",
        6 or 130 => "The RDP client ran out of memory.",
        7 => "The server refused the connection.",
        8 => "The server refused the connection (FIPS policy).",
        9 => "This user isn't allowed to sign in remotely.",
        10 => "The server wants you to sign in again with fresh credentials.",
        128 => "The server ended the session with an RDP error.",
        129 => "The RDP client didn't accept its settings (FreeRDP too old?).",
        131 => "RDP protocol error.",
        132 or 142 or 147 => "Couldn't connect to the remote computer.",
        133 or 154 => "The user name or password is wrong.",
        134 => "Security negotiation failed (NLA/TLS settings don't match the server).",
        135 => "Logon failed.",
        136 => "The account is locked out.",
        140 or 141 => "The host name couldn't be found.",
        144 => "The TLS connection failed.",
        145 or 155 => "Access denied.",
        146 => "The connection was cancelled.",
        148 or 149 or 152 => "The password has expired and must be changed.",
        150 => "The Kerberos server (KDC) can't be reached.",
        151 => "The account is disabled.",
        156 => "An account restriction stops this sign-in.",
        157 => "The account has expired.",
        158 => "This user isn't granted the logon type RDP needs.",
        159 => "No user name or password was given.",
        _ => $"The RDP session ended (FreeRDP exit code {code}).",
    };

    /// <summary>Exit codes that mean the server or network went away, so a quiet reconnect makes sense.</summary>
    public static bool IsNetworkDrop(int code) => code is 128 or 131 or 132 or 142 or 144 or 147;
}

/// <summary>FreeRDP in a window of its own (Open with, several monitors): what mstsc is on Windows.</summary>
public static class FreeRdpExternal
{
    private static readonly HashSet<FreeRdpSession> Running = new();

    public static void Launch(Entry e, HostEndpoint endpoint, ResolvedCredential cred, ResolvedCredential? gateway = null)
    {
        var s = e.Rdp ?? new RdpSettings();
        // Several monitors only work full screen in FreeRDP.
        var full = s.Monitors != RdpMonitors.One;
        var args = FreeRdp.BuildArguments(endpoint, cred, s, new RdpConnectOptions(FullScreen: full, GatewayCredential: gateway, Title: e.Name, OwnFullScreenWindow: full));
        var session = new FreeRdpSession(cred, gateway);
        lock (Running) Running.Add(session);
        session.Exited += _ => { lock (Running) Running.Remove(session); };
        session.Start(args);
    }
}

/// <summary>One running xfreerdp process: starts it, answers its password prompts and reports how it ended.</summary>
public sealed class FreeRdpSession : IDisposable
{
    private Process? _process;
    private readonly ResolvedCredential _cred;
    private readonly ResolvedCredential? _gateway;
    private bool _loggedIn;

    /// <summary>The first lines that show the session is up (FreeRDP logs no explicit "connected" event at WARN).</summary>
    public event Action? Connected;
    /// <summary>The exit code; see <see cref="FreeRdp.DescribeExit"/>.</summary>
    public event Action<int>? Exited;
    /// <summary>FreeRDP's own warnings and errors, for the tab's details.</summary>
    public event Action<string>? Log;

    public FreeRdpSession(ResolvedCredential cred, ResolvedCredential? gatewayCredential = null)
    {
        _cred = cred;
        _gateway = gatewayCredential;
    }

    public bool IsRunning => _process is { HasExited: false };
    public int? ProcessId => _process?.Id;

    public void Start(IEnumerable<string> args)
    {
        var exe = FreeRdp.FindClient() ?? throw new FileNotFoundException(
            "FreeRDP isn't installed. Debian/Ubuntu: sudo apt install freerdp3-x11   Arch: sudo pacman -S freerdp");
        // FreeRDP prints its prompts ("Password: ") with stdio, which holds them back when stdout is a pipe: stdbuf
        // (coreutils) turns that buffering off so each prompt arrives, and is answered, as it's asked.
        var stdbuf = LinuxTools.Find("stdbuf");
        var psi = new ProcessStartInfo(stdbuf ?? exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (stdbuf is not null) { psi.ArgumentList.Add("-o0"); psi.ArgumentList.Add("-e0"); psi.ArgumentList.Add(exe); }
        foreach (var a in args) psi.ArgumentList.Add(a);
        // FreeRDP's X11 client needs X: on Wayland desktops it runs on XWayland like the Avalonia window it docks into.
        psi.Environment.Remove("WAYLAND_DISPLAY");
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.Exited += (_, _) => { try { Exited?.Invoke(_process.ExitCode); } catch (InvalidOperationException) { } };
        _process.Start();
        WriteAnswers();
        _ = Task.Run(() => PumpAsync(_process.StandardOutput));
        _ = Task.Run(() => PumpAsync(_process.StandardError));
        // No prompt within a few seconds and still running: logged in (or waiting for the server, which is the same to the tab).
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (!_loggedIn && IsRunning) { _loggedIn = true; Connected?.Invoke(); }
        });
    }

    /// <summary>Reads FreeRDP's output character by character so prompts without a newline ("Password: ") are seen.</summary>
    private async Task PumpAsync(StreamReader reader)
    {
        var line = new StringBuilder();
        var buf = new char[1];
        try
        {
            while (await reader.ReadAsync(buf, 0, 1) > 0)
            {
                var c = buf[0];
                if (c == '\n')
                {
                    var l = line.ToString().TrimEnd('\r');
                    line.Clear();
                    if (l.Length > 0) Log?.Invoke(l);
                    continue;
                }
                line.Append(c);
            }
        }
        catch (Exception) { /* process gone */ }
    }

    /// <summary>
    /// FreeRDP (/from-stdin:force) reads what it lacks from stdin, one line each, in a fixed order: the RD Gateway's
    /// password first (it connects to the gateway before the server), then the server's user name and domain when the
    /// command line has none, then its password. They're written up front: FreeRDP's prompts are buffered when stdout
    /// is a pipe, so waiting for them isn't reliable.
    /// </summary>
    private void WriteAnswers()
    {
        if (_process is null) return;
        var lines = new List<string>();
        if (_gateway is { UserName.Length: > 0 } g) lines.Add(g.Password ?? "");
        if (_cred.UserName is not { Length: > 0 }) { lines.Add(""); lines.Add(_cred.Domain ?? ""); }
        lines.Add(_cred.Password ?? "");
        try
        {
            foreach (var l in lines) _process.StandardInput.WriteLine(l);
            _process.StandardInput.Flush();
        }
        catch (Exception) { }
    }

    public void Disconnect()
    {
        if (_process is not { HasExited: false } p) return;
        try
        {
            // SIGTERM lets FreeRDP disconnect cleanly; kill if it hangs.
            Process.Start(new ProcessStartInfo("kill", ["-TERM", p.Id.ToString()]) { UseShellExecute = false })?.WaitForExit(1000);
            if (!p.WaitForExit(3000)) p.Kill(true);
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        Connected = null; Log = null; Exited = null;
        Disconnect();
        _process?.Dispose();
    }
}
