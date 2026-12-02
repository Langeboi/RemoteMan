using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteMan.App.Services;

/// <summary>
/// How AI apps start RemoteMan's MCP server: <c>RemoteMan.exe --mcp</c> as a stdio server. The installed exe lives in
/// RemoteMan's "current" folder, which stays put across updates, so the config written once keeps working.
/// </summary>
public static class McpClients
{
    public const string ServerName = "remoteman";
    public const string Arg = "--mcp";

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RemoteMan.exe");

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static JsonObject StdioServer(bool withType = false)
    {
        var o = new JsonObject();
        if (withType) o["type"] = "stdio";
        o["command"] = ExePath;
        o["args"] = new JsonArray(Arg);
        return o;
    }

    /// <summary>The usual mcpServers block (Claude Desktop, Cursor, Windsurf, LM Studio and most others).</summary>
    public static string GenericJson =>
        new JsonObject { ["mcpServers"] = new JsonObject { [ServerName] = StdioServer() } }.ToJsonString(Indented);

    /// <summary>For .vscode/mcp.json or the user's VS Code MCP settings.</summary>
    public static string VsCodeJson =>
        new JsonObject { ["servers"] = new JsonObject { [ServerName] = StdioServer(withType: true) } }.ToJsonString(Indented);

    /// <summary>One command that adds RemoteMan to Claude Code for every project.</summary>
    public static string ClaudeCodeCommand => $"claude mcp add {ServerName} --scope user -- \"{ExePath}\" {Arg}";

    // ---------------- Claude Desktop ----------------
    // Claude Desktop keeps its own settings in claude_desktop_config.json too, and writes the whole file back when it
    // changes a setting or quits. Editing it while Claude runs can therefore be undone a moment later. So: close Claude
    // (it hides in the tray when its window is closed), write the file, check it, and start Claude again.

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Claude Desktop's config files: the normal install (%APPDATA%\Claude), and for the Microsoft Store
    /// install the package's own copy, which Windows reads instead once the app has written one.</summary>
    public static IReadOnlyList<string> ClaudeDesktopConfigs()
    {
        var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
        var store = StorePackages().ToList();
        var installed = Directory.Exists(roaming) || Directory.Exists(Path.Combine(LocalAppData, "AnthropicClaude")) || store.Count > 0;
        if (!installed) return [];
        // The normal file always: a Store install that hasn't written its own copy yet reads this one.
        var list = new List<string> { Path.Combine(roaming, "claude_desktop_config.json") };
        list.AddRange(store.Select(pkg => Path.Combine(pkg, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json")));
        return list;
    }

    /// <summary>Claude's Microsoft Store package folders (%LOCALAPPDATA%\Packages\Claude_…).</summary>
    private static IEnumerable<string> StorePackages()
    {
        var packages = Path.Combine(LocalAppData, "Packages");
        string[] dirs = [];
        try { if (Directory.Exists(packages)) dirs = Directory.GetDirectories(packages, "*Claude*"); } catch (Exception) { }
        return dirs.Where(d => Path.GetFileName(d).StartsWith("Claude_", StringComparison.OrdinalIgnoreCase)
                               || Path.GetFileName(d).Contains(".Claude_", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Where Claude Desktop writes its MCP logs (mcp.log and mcp-server-remoteman.log), for the user to check.</summary>
    public static IReadOnlyList<string> ClaudeDesktopLogFolders() =>
        ClaudeDesktopConfigs().Select(f => Path.Combine(Path.GetDirectoryName(f)!, "logs")).Distinct().ToList();

    /// <summary>RemoteMan's own note of each time an AI app started <c>RemoteMan.exe --mcp</c>.</summary>
    public static string BridgeLog => Path.Combine(LocalAppData, "RemoteMan", "mcp-bridge.log");

    public static void LogBridge(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BridgeLog)!);
            var info = new FileInfo(BridgeLog);
            if (info.Exists && info.Length > 256 * 1024) File.Delete(BridgeLog);
            File.AppendAllText(BridgeLog, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] pid {Environment.ProcessId}: {line}\n");
        }
        catch (Exception) { }
    }

    /// <summary>When an AI app last started the bridge (the log's last write), or null if never.</summary>
    public static DateTime? LastBridgeStart => File.Exists(BridgeLog) ? File.GetLastWriteTime(BridgeLog) : null;

    /// <summary>The running Claude Desktop processes (not Claude Code, which is also claude.exe).</summary>
    private static List<Process> ClaudeDesktopProcesses()
    {
        var found = new List<Process>();
        foreach (var p in Process.GetProcessesByName("claude"))
        {
            string? path = null;
            try { path = p.MainModule?.FileName; } catch (Exception) { }
            if (path is null) { p.Dispose(); continue; }
            var dir = Path.GetDirectoryName(path) ?? "";
            var desktop = path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) && path.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                          || path.Contains(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase)
                          || File.Exists(Path.Combine(dir, "resources", "app.asar"));
            if (desktop) found.Add(p); else p.Dispose();
        }
        return found;
    }

    public static bool ClaudeDesktopRunning
    {
        get
        {
            var list = ClaudeDesktopProcesses();
            foreach (var p in list) p.Dispose();
            return list.Count > 0;
        }
    }

    /// <summary>How to start Claude again: its Store app id, or its exe.</summary>
    private sealed record Relaunch(string? AppUserModelId, string? Exe);

    private static Relaunch? RelaunchInfo(IEnumerable<Process> running)
    {
        foreach (var p in running)
        {
            if (AppUserModelId(p) is { } aumid) return new Relaunch(aumid, null);
            string? path = null;
            try { path = p.MainModule?.FileName; } catch (Exception) { }
            if (path is null) continue;
            // The classic install's launcher picks the newest app-x.y.z folder itself.
            var stub = Path.Combine(LocalAppData, "AnthropicClaude", "claude.exe");
            return new Relaunch(null, path.Contains(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase) && File.Exists(stub) ? stub : path);
        }
        return null;
    }

    /// <summary>Starts Claude Desktop: the one that was running, or else whichever install is found.</summary>
    private static bool StartClaude(Relaunch? how)
    {
        try
        {
            if (how?.AppUserModelId is { } aumid)
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{aumid}") { UseShellExecute = false });
            else if (how?.Exe is { } exe)
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            else if (Path.Combine(LocalAppData, "AnthropicClaude", "claude.exe") is var stub && File.Exists(stub))
                Process.Start(new ProcessStartInfo(stub) { UseShellExecute = true });
            else return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Adds (or updates) RemoteMan in Claude Desktop's config. When Claude is running, <paramref name="mayRestart"/> is asked
    /// first; Claude is then closed (tray included) before the file is written, and started again afterwards.
    /// </summary>
    public static async Task<(bool Ok, string Text, bool Restarted)> AddToClaudeDesktopAsync(Func<bool> mayRestart)
    {
        var targets = ClaudeDesktopConfigs();
        if (targets.Count == 0)
            return (false, "Claude Desktop isn't installed for this Windows user. Install it from claude.ai/download, open it once, then try again.", false);

        var running = ClaudeDesktopProcesses();
        Relaunch? relaunch = null;
        try
        {
            if (running.Count > 0)
            {
                if (!mayRestart())
                    return (false, "Not added. Claude Desktop has to close for this, or it puts its old settings back when it quits.", false);
                relaunch = RelaunchInfo(running);
                foreach (var p in running) { try { p.Kill(entireProcessTree: true); } catch (Exception) { } }
                foreach (var p in running) { try { await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token); } catch (Exception) { } }
                await Task.Delay(500);
                if (ClaudeDesktopRunning)
                    return (false, "Claude Desktop didn't close. Quit it from its tray icon (right-click > Quit), then press Add again.", false);
            }
        }
        finally { foreach (var p in running) p.Dispose(); }

        foreach (var file in targets)
            if (Write(file) is { } problem) return (false, problem, false);

        if (running.Count == 0)
            return (true, "Added to Claude Desktop. Open Claude Desktop and RemoteMan's tools show up under the tools (search and tools) button.", false);
        var started = StartClaude(relaunch);
        return started
            ? (true, "Added. Claude Desktop is starting again; waiting for it to connect…", true)
            : (true, "Added. Open Claude Desktop again to load RemoteMan.", false);
    }

    /// <summary>Writes the remoteman entry into one config file, keeping everything else, and reads it back.</summary>
    private static string? Write(string file)
    {
        JsonObject root;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            root = text.Trim().Length == 0 ? new JsonObject()
                : JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                  ?? throw new JsonException("not an object");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return $"Couldn't read {file}: {ex.Message}. Fix or remove it, or use Copy JSON and paste it in yourself.";
        }
        if (root["mcpServers"] is not JsonObject servers) root["mcpServers"] = servers = new JsonObject();
        servers[ServerName] = StdioServer();
        try
        {
            if (File.Exists(file)) File.Copy(file, file + ".bak", overwrite: true);
            File.WriteAllText(file, root.ToJsonString(Indented));
            var back = JsonNode.Parse(File.ReadAllText(file));
            if ((string?)back?["mcpServers"]?[ServerName]?["command"] != ExePath) return $"Wrote {file}, but reading it back didn't show RemoteMan in it.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return $"Couldn't write {file}: {ex.Message}";
        }
        return null;
    }

    // Store apps: the process's app id ("Claude_pzs8sxrjxfjjc!Claude") is how Windows starts them again.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder? id);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static string? AppUserModelId(Process p)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, p.Id);
        if (h == IntPtr.Zero) return null;
        try
        {
            uint len = 0;
            if (GetApplicationUserModelId(h, ref len, null) != 122 /* ERROR_INSUFFICIENT_BUFFER */ || len == 0) return null;
            var sb = new StringBuilder((int)len);
            return GetApplicationUserModelId(h, ref len, sb) == 0 ? sb.ToString() : null;
        }
        catch (Exception) { return null; }
        finally { CloseHandle(h); }
    }
}
