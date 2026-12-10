using System.Diagnostics;

namespace RemoteMan.Protocols.Linux;

/// <summary>Finding and starting the helper programs RemoteMan uses on Linux (FreeRDP, viewers, terminals, file managers).</summary>
public static class LinuxTools
{
    /// <summary>Full path of the first of <paramref name="names"/> found on PATH (or given as an absolute path), else null.</summary>
    public static string? Find(params string[] names)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(["/usr/local/bin", "/usr/bin", "/bin", "/snap/bin", "/var/lib/flatpak/exports/bin",
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin")])
            .Distinct();
        foreach (var n in names)
        {
            if (Path.IsPathRooted(n)) { if (IsExecutable(n)) return n; continue; }
            foreach (var d in dirs)
            {
                var p = Path.Combine(d, n);
                if (IsExecutable(p)) return p;
            }
        }
        return null;
    }

    private static bool IsExecutable(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Terminal emulators in order of preference: the desktop's own first, then common ones.</summary>
    private static readonly (string Exe, string[] RunArgs)[] Terminals =
    [
        ("x-terminal-emulator", ["-e"]),   // Debian alternatives: whatever the user picked
        ("kgx", ["--"]),                    // GNOME Console
        ("gnome-terminal", ["--"]),
        ("konsole", ["-e"]),
        ("xfce4-terminal", ["-x"]),
        ("tilix", ["-e"]),
        ("alacritty", ["-e"]),
        ("kitty", []),
        ("wezterm", ["start", "--"]),
        ("foot", []),
        ("xterm", ["-e"]),
    ];

    /// <summary>Runs a console program in a new terminal window. Throws when no terminal emulator is installed.</summary>
    public static Process? RunInTerminal(string exe, IEnumerable<string> args, IDictionary<string, string>? env = null, string? title = null)
    {
        foreach (var (term, runArgs) in Terminals)
        {
            if (Find(term) is not { } path) continue;
            var psi = new ProcessStartInfo(path) { UseShellExecute = false };
            if (title is not null && term is "konsole" or "xterm") { psi.ArgumentList.Add("-T"); psi.ArgumentList.Add(title); }
            foreach (var a in runArgs) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add(exe);
            foreach (var a in args) psi.ArgumentList.Add(a);
            if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
            return Process.Start(psi);
        }
        throw new FileNotFoundException("No terminal emulator found (install gnome-terminal, konsole, xterm or similar).");
    }

    /// <summary>Opens a URL or file with the desktop's default handler (xdg-open).</summary>
    public static void Open(string target)
    {
        var psi = new ProcessStartInfo(Find("xdg-open", "gio") ?? "xdg-open") { UseShellExecute = false };
        if (Path.GetFileName(psi.FileName) == "gio") psi.ArgumentList.Add("open");
        psi.ArgumentList.Add(target);
        Process.Start(psi);
    }
}
