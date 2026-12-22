using System.IO;
using System.Windows;
using Velopack;

namespace RemoteMan.App;

public static class Program
{
    private static string LogDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteMan");
    public static string CrashLog => Path.Combine(LogDir, "crash.log");

    [STAThread]
    public static void Main(string[] args)
    {
        // Started by an AI app (Claude Desktop, Claude Code, VS Code…) as its MCP server: pass its stdio through to the
        // running RemoteMan and exit when the app closes the pipe. No window, no update check, no crash marker.
        if (args.Contains(Services.McpClients.Arg))
        {
            RunMcpBridge();
            return;
        }

        // Must run first: Velopack uses it to handle install, update and uninstall hooks,
        // and to finish an update that was downloaded before the last exit.
        VelopackApp.Build()
            .OnFirstRun(_ => Updates.LaunchInfo.FirstRunAfterInstall = true)
            .Run();

        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportCrash(e.ExceptionObject as Exception);
        // A task nobody awaited failed: it doesn't end the app, but keep it for the log.
        TaskScheduler.UnobservedTaskException += (_, e) => { WriteLog(e.Exception, "unobserved task"); e.SetObserved(); };
        RecordLastRun();
        // Runs on a normal exit and on Environment.Exit (an update restart), not when the process is torn down.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EndRun();
        try
        {
            var app = new App();
            app.DispatcherUnhandledException += (_, e) =>
            {
                // A blocked DLL can't be carried on from: every use of it fails the same way, and at startup there's
                // no window yet, so the process would stay running with nothing on screen. Explain and exit.
                if (BlockedByAppControl(e.Exception) is not null) { ReportCrash(e.Exception); return; }
                // An error inside the UI shouldn't take open sessions down with it: log, tell, carry on.
                WriteLog(e.Exception);
                e.Handled = true;
                ShowError("Something went wrong", e.Exception.Message);
            };
            app.InitializeComponent();
            app.Run();
        }
        catch (Exception ex)
        {
            ReportCrash(ex);
        }
    }

    private static void RunMcpBridge()
    {
        var version = Updates.UpdateService.ReadCurrentVersion();
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();
            // A note per start, so "did Claude even start RemoteMan?" has an answer (AI box and the log file).
            Services.McpClients.LogBridge($"started by an AI app (version {version}, parent pid {ParentPid()})");
            new RemoteMan.Core.Mcp.McpBridge(version) { Log = Services.McpClients.LogBridge }.RunAsync(stdin, stdout).GetAwaiter().GetResult();
            Services.McpClients.LogBridge("AI app closed the connection");
        }
        catch (Exception ex)
        {
            Services.McpClients.LogBridge($"failed: {ex.GetBaseException().Message}");
            WriteLog(ex, "MCP bridge");
        }
    }

    private static string ParentPid()
    {
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            var info = new ProcessBasicInformation();
            return NtQueryInformationProcess(p.Handle, 0, ref info, System.Runtime.InteropServices.Marshal.SizeOf(info), out _) == 0
                ? info.InheritedFromUniqueProcessId.ToString() : "?";
        }
        catch (Exception) { return "?"; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

    /// <summary>A startup failure would otherwise exit silently: save it and show it.</summary>
    private static void ReportCrash(Exception? ex)
    {
        if (ex is null) return;
        WriteLog(ex);
        if (BlockedByAppControl(ex) is { } blocked)
            ShowError("Windows blocked RemoteMan", BlockedMessage(blocked), withLog: false);
        else
            ShowError("RemoteMan couldn't start", ex.GetBaseException().Message);
        Environment.Exit(1);
    }

    // ── Blocked by Smart App Control or an App Control (WDAC) policy ──────────────────────────────────────────
    // Windows refuses to load a file it doesn't trust: unsigned, and (for Smart App Control) not yet known to
    // Microsoft's cloud reputation service. The loader then throws FileLoadException with one of these codes.
    // Nothing in the app can work around it; the fix is a signed build. Until then, say what happened in plain
    // words instead of a raw loader error. This code lives in RemoteMan.dll and touches no other assembly, so it
    // still runs when RemoteMan.Core.dll (or any other of our DLLs) is the file that was blocked.

    private static readonly HashSet<int> AppControlErrors =
    [
        4551, // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION: "An Application Control policy has blocked this file."
        4580, // ERROR_SYSTEM_INTEGRITY_REPUTATION_MALICIOUS
        4581, // ERROR_SYSTEM_INTEGRITY_REPUTATION_PUA
        4582, // ERROR_SYSTEM_INTEGRITY_REPUTATION_DANGEROUS_EXT
        4583, // ERROR_SYSTEM_INTEGRITY_REPUTATION_OFFLINE
    ];

    /// <summary>The blocked file's name when <paramref name="ex"/> (or an exception inside it) is an App Control block.</summary>
    internal static string? BlockedByAppControl(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            // HRESULT_FROM_WIN32(code) = 0x8007xxxx.
            if ((uint)e.HResult >> 16 == 0x8007 && AppControlErrors.Contains(e.HResult & 0xFFFF))
                return Path.GetFileName((e as FileLoadException)?.FileName ?? "") is { Length: > 0 } name ? name : "a RemoteMan file";
            if (e is AggregateException agg)
                foreach (var inner in agg.InnerExceptions)
                    if (BlockedByAppControl(inner) is { } found) return found;
        }
        return null;
    }

    private static string BlockedMessage(string file) =>
        $"Windows wouldn't let RemoteMan load {file}: \"An Application Control policy has blocked this file.\"\n\n" +
        "This build of RemoteMan isn't code-signed yet, and this PC only runs signed or well-known apps. " +
        "That's Smart App Control on a personal PC, or an App Control policy on a work or school PC.\n\n" +
        "What you can do:\n" +
        "• Personal PC: Windows Security > App & browser control > Smart App Control settings. " +
        "If it's On, RemoteMan can't run until a signed build is out (or you turn Smart App Control off).\n" +
        "• Work or school PC: your IT department controls this policy; ask them to allow RemoteMan.\n\n" +
        $"Details were saved to {CrashLog}";

    /// <summary>The themed error box, with a button to open the log. Falls back to the plain Windows box
    /// if WPF itself is what broke.</summary>
    private static void ShowError(string title, string message, bool withLog = true)
    {
        var text = withLog ? $"{message}\n\nDetails were saved to {CrashLog}" : message;
        try
        {
            if (Views.ChoiceDialog.Show(null, title, text, ["OK", "Open log"], Views.DialogIcon.Error) == 1)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(CrashLog) { UseShellExecute = true });
        }
        catch (Exception)
        {
            try { MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.Error); } catch (Exception) { }
        }
    }

    private static void WriteLog(Exception ex, string? what = null) =>
        WriteLog($"{(what is null ? "" : what + ": ")}{ex}");

    private static void WriteLog(string text)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(CrashLog, $"[{DateTimeOffset.Now:O}] {typeof(Program).Assembly.GetName().Version}\n{text}\n\n");
        }
        catch (Exception) { }
    }

    // ── Crashes that skip the handlers above ─────────────────────────────────────────────────────────────────
    // A crash inside native code (the RDP control, WebView2, a driver) or a stack overflow ends the process
    // before any .NET handler runs. A marker file is written at start and removed on a normal exit; if it's
    // still there at the next start, the last run died that way, and Windows' own record of it (Event Viewer,
    // Application log) is copied into crash.log so it can be sent along like any other crash.

    private static string RunMarker => Path.Combine(LogDir, "running");

    private static void RecordLastRun()
    {
        try
        {
            if (File.Exists(RunMarker))
            {
                var started = File.GetLastWriteTime(RunMarker);
                var other = File.ReadAllText(RunMarker).Trim();
                // Another copy still running (a second window) isn't a crash.
                if (!(int.TryParse(other, out var pid) && IsRemoteMan(pid)) && WindowsCrashRecord(started) is { } record)
                    WriteLog($"The previous run (started {started:yyyy-MM-dd HH:mm:ss}) crashed outside .NET; Windows recorded:\n{record}");
            }
            Directory.CreateDirectory(LogDir);
            File.WriteAllText(RunMarker, Environment.ProcessId.ToString());
        }
        catch (Exception) { }
    }

    private static void EndRun()
    {
        try
        {
            if (File.Exists(RunMarker) && File.ReadAllText(RunMarker).Trim() == Environment.ProcessId.ToString()) File.Delete(RunMarker);
        }
        catch (Exception) { }
    }

    private static bool IsRemoteMan(int pid)
    {
        if (pid == Environment.ProcessId) return false;
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return p.ProcessName.Equals(System.Diagnostics.Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; }
    }

    /// <summary>Windows' Application log entries about RemoteMan since <paramref name="since"/> (the crash itself).</summary>
    private static string? WindowsCrashRecord(DateTime since)
    {
        try
        {
            using var log = new System.Diagnostics.EventLog("Application");
            var exe = Path.GetFileName(Environment.ProcessPath ?? "RemoteMan.exe");
            var hits = new List<string>();
            for (var i = log.Entries.Count - 1; i >= 0 && hits.Count < 3; i--)
            {
                var e = log.Entries[i];
                if (e.TimeGenerated < since) break;
                if (e.EntryType != System.Diagnostics.EventLogEntryType.Error) continue;
                if (e.Source is not ("Application Error" or ".NET Runtime" or "Application Hang")) continue;
                if (!e.Message.Contains(exe, StringComparison.OrdinalIgnoreCase)) continue;
                hits.Add($"Windows Event Log, {e.Source}, {e.TimeGenerated:yyyy-MM-dd HH:mm:ss}:\n{e.Message.Trim()}");
            }
            // Nothing recorded: ended from Task Manager, a shutdown, or a crash already in the log above.
            return hits.Count == 0 ? null : string.Join("\n\n", hits);
        }
        catch (Exception ex) { return $"Couldn't read the Windows event log: {ex.Message}"; }
    }
}
