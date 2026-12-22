using System.Reflection;

namespace RemoteMan.App.Updates;

/// <summary>The running build's version and where releases live; the update service keeps <see cref="CurrentVersion"/> current.</summary>
public static class AppInfo
{
    public const string RepositoryUrl = "https://github.com/Langeboi/RemoteMan";
    public static string ReleasesUrl => RepositoryUrl + "/releases";

    public static string CurrentVersion { get; set; } = ReadCurrentVersion();

    /// <summary>The version this build carries (also used by the MCP bridge, which never starts the update service).</summary>
    public static string ReadCurrentVersion()
    {
        var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (info is null) return "dev";
        var plus = info.IndexOf('+');
        return plus > 0 ? info[..plus] : info;
    }
}
