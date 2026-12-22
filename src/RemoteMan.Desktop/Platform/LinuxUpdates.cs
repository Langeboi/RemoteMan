using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using RemoteMan.App.Updates;

namespace RemoteMan.Desktop.Platform;

/// <summary>
/// Updates for the Linux app. Packages come from the GitHub releases (.deb, Arch .pkg.tar.zst, tar.gz): this finds the
/// newest one on the chosen channel (releases or test builds), downloads the package that fits this computer, and
/// installs it with the system's package manager through pkexec, or shows the command to run.
/// </summary>
public static class LinuxUpdates
{
    public sealed record Release(string Tag, string Version, string PageUrl, IReadOnlyList<(string Name, string Url)> Assets);

    public enum PackageKind { Deb, Arch, Other }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    static LinuxUpdates()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("RemoteMan-Linux-Updater");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static bool UsesTestBuilds(UpdatePrefs prefs) =>
        prefs.Channel is { } c ? c == "test" : AppInfo.CurrentVersion.Contains("-ci.", StringComparison.Ordinal);

    /// <summary>How RemoteMan was installed here: a .deb, an Arch package, or by hand from the tar.gz.</summary>
    public static PackageKind Installed()
    {
        if (Runs("dpkg-query", "-W remoteman")) return PackageKind.Deb;
        if (Runs("pacman", "-Q remoteman")) return PackageKind.Arch;
        return PackageKind.Other;
    }

    private static bool Runs(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (p is null) return false;
            p.WaitForExit(3000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The newest release on the channel, or null when there is none.</summary>
    public static async Task<Release?> LatestAsync(bool test, CancellationToken ct = default)
    {
        var url = $"https://api.github.com/repos/{AppInfo.RepositoryUrl["https://github.com/".Length..]}/releases?per_page=30";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.GetProperty("draft").GetBoolean()) continue;
            var tag = r.GetProperty("tag_name").GetString() ?? "";
            string? version = test
                ? tag.StartsWith("test-", StringComparison.Ordinal) ? tag["test-".Length..] : null
                : tag.StartsWith('v') && !r.GetProperty("prerelease").GetBoolean() ? tag[1..] : null;
            if (version is null) continue;
            var assets = r.GetProperty("assets").EnumerateArray()
                .Select(a => (a.GetProperty("name").GetString() ?? "", a.GetProperty("browser_download_url").GetString() ?? "")).ToList();
            if (!assets.Any(a => a.Item1.EndsWith(".deb", StringComparison.Ordinal) || a.Item1.EndsWith(".pkg.tar.zst", StringComparison.Ordinal))) continue;
            return new Release(tag, version, r.GetProperty("html_url").GetString() ?? AppInfo.ReleasesUrl, assets);
        }
        return null;
    }

    /// <summary>True when <paramref name="candidate"/> is newer than <paramref name="current"/> ("0.3.0-ci.598" style versions).</summary>
    public static bool IsNewer(string candidate, string current)
    {
        static (Version Base, long Build) Parse(string v)
        {
            var dash = v.IndexOf('-');
            var core = dash < 0 ? v : v[..dash];
            if (!Version.TryParse(core, out var b)) b = new Version(0, 0);
            // A release (no -ci.N) ranks above the test builds that led to it.
            var build = long.MaxValue;
            var ci = v.IndexOf("-ci.", StringComparison.Ordinal);
            if (ci >= 0 && long.TryParse(v[(ci + 4)..], out var n)) build = n;
            else if (dash >= 0) build = 0;
            return (b, build);
        }
        var (cb, cn) = Parse(candidate);
        var (ub, un) = Parse(current);
        var c = cb.CompareTo(ub);
        return c > 0 || (c == 0 && cn > un);
    }

    /// <summary>The release's package for this computer, or null (installed from the tar.gz).</summary>
    public static (string Name, string Url)? PackageFor(Release r, PackageKind kind) => kind switch
    {
        PackageKind.Deb => r.Assets.FirstOrDefault(a => a.Name.EndsWith("_amd64.deb", StringComparison.Ordinal)) is { Name.Length: > 0 } d ? d : null,
        PackageKind.Arch => r.Assets.FirstOrDefault(a => a.Name.EndsWith("x86_64.pkg.tar.zst", StringComparison.Ordinal)) is { Name.Length: > 0 } a ? a : null,
        _ => null,
    };

    public static async Task<string> DownloadAsync((string Name, string Url) asset, IProgress<double>? progress, CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "remoteman-update");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, asset.Name);
        using var resp = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(path);
        var buf = new byte[81920];
        long done = 0;
        int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            done += n;
            if (total > 0) progress?.Report(done * 100.0 / total);
        }
        return path;
    }

    /// <summary>The command that installs a downloaded package.</summary>
    public static string InstallCommand(PackageKind kind, string file) => kind switch
    {
        PackageKind.Deb => $"sudo apt install -y '{file}'",
        PackageKind.Arch => $"sudo pacman -U --noconfirm '{file}'",
        _ => "",
    };

    /// <summary>Installs through pkexec (the desktop's password prompt). False when pkexec is missing or the install failed.</summary>
    public static async Task<(bool Ok, string Output)> InstallAsync(PackageKind kind, string file)
    {
        var (exe, args) = kind switch
        {
            PackageKind.Deb => ("apt", new[] { "install", "-y", file }),
            PackageKind.Arch => ("pacman", new[] { "-U", "--noconfirm", file }),
            _ => ("", Array.Empty<string>()),
        };
        if (exe.Length == 0) return (false, "");
        try
        {
            var psi = new ProcessStartInfo("pkexec") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(exe);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return (false, "");
            var output = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode == 0, output.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
