using System.Diagnostics;
using RemoteMan.Core.Model;

namespace RemoteMan.Protocols.Vnc;

/// <summary>
/// MVP: VNC opens in an installed viewer. An embedded viewer (e.g. RemoteViewing / a
/// managed RFB client) can replace this later without changing entries.
/// </summary>
public static class VncLauncher
{
    private static readonly Dictionary<VncViewer, string[]> Candidates = new()
    {
        [VncViewer.TigerVnc] = [@"%ProgramFiles%\TigerVNC\vncviewer.exe", @"%ProgramFiles(x86)%\TigerVNC\vncviewer.exe"],
        [VncViewer.TightVnc] = [@"%ProgramFiles%\TightVNC\tvnviewer.exe"],
        [VncViewer.RealVnc] = [@"%ProgramFiles%\RealVNC\VNC Viewer\vncviewer.exe"],
        [VncViewer.UltraVnc] = [@"%ProgramFiles%\uvnc bvba\UltraVNC\vncviewer.exe"],
    };

    /// <summary>Linux viewers by kind; UltraVNC has no Linux build, so any installed viewer stands in for it.</summary>
    private static readonly Dictionary<VncViewer, string[]> LinuxCandidates = new()
    {
        [VncViewer.TigerVnc] = ["xtigervncviewer", "vncviewer"],
        [VncViewer.TightVnc] = ["xtightvncviewer", "vncviewer"],
        [VncViewer.RealVnc] = ["/opt/VNC/bin/vncviewer", "vncviewer"],
        [VncViewer.UltraVnc] = ["vncviewer", "xtigervncviewer", "xtightvncviewer"],
    };

    public static bool IsAvailable(VncViewer viewer) => OperatingSystem.IsLinux()
        ? Linux.LinuxTools.Find(LinuxCandidates[viewer]) is not null || Linux.LinuxTools.Find("remmina") is not null
        : Candidates[viewer].Select(Environment.ExpandEnvironmentVariables).Any(File.Exists);

    public static void Open(HostEndpoint ep, VncSettings s)
    {
        if (OperatingSystem.IsLinux()) { OpenLinux(ep, s); return; }
        var exe = Candidates[s.Viewer].Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(File.Exists)
                  ?? throw new FileNotFoundException($"{s.Viewer} viewer not found.");
        var target = $"{ep.Host}::{ep.Port}";
        var args = s.Viewer switch
        {
            VncViewer.TigerVnc => (s.ViewOnly ? "-ViewOnly " : "") + target,
            VncViewer.TightVnc => $"{target}" + (s.ViewOnly ? " -viewonly" : ""),
            VncViewer.UltraVnc => $"{target}" + (s.ViewOnly ? " /viewonly" : ""),
            _ => target,
        };
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false });
    }

    private static void OpenLinux(HostEndpoint ep, VncSettings s)
    {
        if (Linux.LinuxTools.Find(LinuxCandidates[s.Viewer]) is { } exe)
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            if (s.ViewOnly) psi.ArgumentList.Add(Path.GetFileName(exe).Contains("tight") ? "-viewonly" : "-ViewOnly");
            psi.ArgumentList.Add($"{ep.Host}::{ep.Port}");
            Process.Start(psi);
            return;
        }
        if (Linux.LinuxTools.Find("remmina") is { } remmina)
        {
            Process.Start(new ProcessStartInfo(remmina) { UseShellExecute = false, ArgumentList = { "-c", $"vnc://{ep.Host}:{ep.Port}" } });
            return;
        }
        throw new FileNotFoundException("No VNC viewer found. Debian/Ubuntu: sudo apt install tigervnc-viewer   Arch: sudo pacman -S tigervnc");
    }
}
