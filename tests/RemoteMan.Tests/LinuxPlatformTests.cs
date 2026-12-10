using System.Diagnostics;
using RemoteMan.Core.Model;
using RemoteMan.Core.Security;
using RemoteMan.Protocols;
using RemoteMan.Protocols.Linux;
using RemoteMan.Protocols.Rdp;
using Xunit;

namespace RemoteMan.Tests;

public class LinuxPlatformTests
{
    private static readonly ResolvedCredential Cred = new("admin", "LAB", "s3cret!", null, null);

    [Fact]
    public void FreeRdpArgumentsKeepThePasswordOffTheCommandLine()
    {
        var args = FreeRdp.BuildArguments(new HostEndpoint("dc01.lab.local", 3389), Cred, new RdpSettings(), parentWindow: 0x2a00007, width: 1280, height: 720);
        Assert.Contains("/v:dc01.lab.local", args);
        Assert.Contains("/u:admin", args);
        Assert.Contains("/d:LAB", args);
        Assert.Contains("/from-stdin:force", args);
        Assert.Contains("/cert:ignore", args);
        Assert.Contains("/parent-window:44040199", args);
        Assert.Contains("+dynamic-resolution", args);
        Assert.Contains("+auto-reconnect", args);
        Assert.DoesNotContain(args, a => a.Contains("s3cret!"));
    }

    [Fact]
    public void FreeRdpArgumentsFollowTheEntrySettings()
    {
        var s = new RdpSettings
        {
            IgnoreCertificateErrors = false, DesktopWidth = 1920, DesktopHeight = 1080, AdminSession = true, RedirectClipboard = false,
            Audio = RdpAudio.Off, Speed = RdpSpeed.Slow, UseRdGateway = true, GatewayHost = "gw.lab.local", GatewayBypassLocal = false,
            Monitors = RdpMonitors.All, WindowsKeys = RdpKeys.Local,
        };
        var args = FreeRdp.BuildArguments(new HostEndpoint("10.0.0.5", 3390), Cred, s,
            new RdpConnectOptions(GatewayCredential: new ResolvedCredential("gwuser", null, "gwpass", null, null)));
        Assert.Contains("/v:10.0.0.5:3390", args);
        Assert.Contains("/cert:tofu", args);
        Assert.Contains("/size:1920x1080", args);
        Assert.DoesNotContain("+dynamic-resolution", args);
        Assert.Contains("+admin", args);
        Assert.Contains("-clipboard", args);
        Assert.Contains("/audio-mode:2", args);
        Assert.Contains("/network:modem", args);
        Assert.DoesNotContain("/gfx", args);
        Assert.Contains("+multimon", args);
        Assert.Contains("-grab-keyboard", args);
        Assert.Contains("/gateway:g:gw.lab.local,u:gwuser,d:,usage-method:direct", args);
        Assert.DoesNotContain(args, a => a.Contains("gwpass"));
    }

    [Fact]
    public void FreeRdpExitCodesReadLikeTheWindowsClient()
    {
        Assert.Null(FreeRdp.DescribeExit(0));
        Assert.Null(FreeRdp.DescribeExit(11));
        Assert.Equal("The user name or password is wrong.", FreeRdp.DescribeExit(133));
        Assert.True(FreeRdp.IsNetworkDrop(132));
        Assert.False(FreeRdp.IsNetworkDrop(133));
    }

    /// <summary>The installed xfreerdp3 accepts every switch we build (a parse error exits with 129 at once).
    /// Runs only where FreeRDP and Xvfb are installed (the Linux CI job installs both).</summary>
    [Fact]
    public void InstalledFreeRdpAcceptsTheArguments()
    {
        if (!OperatingSystem.IsLinux() || FreeRdp.FindClient() is not { } exe || LinuxTools.Find("xvfb-run") is not { } xvfb) return;
        var s = new RdpSettings { RedirectDrives = true, RedirectPrinters = true, Microphone = true, UseRdGateway = true, GatewayHost = "127.0.0.1", ScalePercent = 150 };
        var args = FreeRdp.BuildArguments(new HostEndpoint("127.0.0.1", 1), new ResolvedCredential("u", "d", null, null, null), s,
            transferFolder: Path.GetTempPath());
        var psi = new ProcessStartInfo(xvfb) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(exe);
        foreach (var a in args.Where(a => a != "/from-stdin:force")) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("/p:x");
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30000)) { p.Kill(true); return; }  // still trying to connect: the switches parsed
        Assert.True(p.ExitCode != 129, "FreeRDP refused its arguments: " + err.Result);
    }

    [Fact]
    public void KeyringProtectorRoundTripsAndExplainsWindowsSecrets()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var p = new KeyringSecretProtector(key);
        var t = p.Protect("hunter2 æøå");
        Assert.StartsWith("K1", t);
        Assert.Equal("hunter2 æøå", p.Unprotect(t));
        Assert.NotEqual(t, p.Protect("hunter2 æøå"));
        var ex = Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => p.Unprotect("D1AAAA"));
        Assert.Contains("Windows", ex.Message);
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => new KeyringSecretProtector(new byte[32]).Unprotect(t));
    }

    [Fact]
    public void ProtectedSecretsAreRecognisedOnBothPlatforms()
    {
        // The gateway token is saved protected: "K1…" on Linux must be unprotected too, not only Windows' "D1…".
        Assert.True(KeyringSecretProtector.LooksProtected(new KeyringSecretProtector(new byte[32]).Protect("token")));
        Assert.True(KeyringSecretProtector.LooksProtected("D1AAAA"));
        Assert.False(KeyringSecretProtector.LooksProtected("plain-token"));
        Assert.False(KeyringSecretProtector.LooksProtected(null));
    }
}
