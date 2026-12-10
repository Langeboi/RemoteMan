using Avalonia;
using RemoteMan.App.Services;

namespace RemoteMan.Desktop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Started by an AI app (Claude Code, VS Code…) as its MCP server: pass its stdio through to the running RemoteMan.
        if (args.Contains(McpClients.Arg))
        {
            RunMcpBridge();
            return;
        }
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "app");
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        // RDP tabs dock FreeRDP's X11 window and the web view is GTK on X11, so the app runs on X11 (XWayland on Wayland).
        .With(new X11PlatformOptions { WmClass = "remoteman" })
        .LogToTrace();

    private static void RunMcpBridge()
    {
        var version = RemoteMan.App.Updates.AppInfo.CurrentVersion;
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();
            McpClients.LogBridge($"started by an AI app (version {version})");
            new RemoteMan.Core.Mcp.McpBridge(version) { Log = McpClients.LogBridge }.RunAsync(stdin, stdout).GetAwaiter().GetResult();
            McpClients.LogBridge("AI app closed the connection");
        }
        catch (Exception ex) { McpClients.LogBridge($"failed: {ex.GetBaseException().Message}"); }
    }
}

/// <summary>Crashes go to ~/.config/RemoteMan/logs/crash.log, like the Windows app's.</summary>
public static class CrashLog
{
    public static string Dir => Path.Combine(RemoteMan.App.Services.AppPaths.Root, "logs");

    public static void Write(Exception ex, string where)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(Path.Combine(Dir, "crash.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where}: {ex}\n\n");
        }
        catch (Exception) { }
    }
}
