using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Model;
using RemoteMan.Protocols.Ssh;
using RemoteMan.Protocols.Terminal;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>
/// SSH, Telnet and serial tabs: the Windows app's xterm.js page in a web view (WebKitGTK on Linux), fed by the
/// same SSH.NET, Telnet and serial channels. Output is batched per frame; copy on select and paste on right click
/// work as on Windows. Reconnects on a dropped connection, writes the session log and runs the login script.
/// </summary>
public sealed class TerminalView : Border
{
    private static readonly KnownHosts KnownHosts = new(AppPaths.KnownHosts);

    private readonly SshSessionViewModel _vm;
    private readonly NativeWebView _web = new();
    private SshSession? _ssh;
    private ITerminalChannel? _chan;
    private readonly StringBuilder _pending = new();
    private readonly DispatcherTimer _flush;
    private bool _flushing, _termReady, _closing;
    private uint _cols = 80, _rows = 24;
    private int _reconnects;
    private readonly List<string> _early = new();
    private readonly TaskCompletionSource<(uint Cols, uint Rows)> _termSize = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StreamWriter? _log;
    private bool _logAtLineStart = true;
    private RemoteMan.Core.Terminal.LoginScriptRunner? _script;

    /// <summary>Keys and pastes from the page. Set by the SSH tab for broadcast typing; otherwise they go to the channel.</summary>
    /// <summary>Ctrl+Shift+E, S or M pressed in the terminal page (WebKit keeps those keys from the window).</summary>
    public Action<string>? Shortcut { get; set; }

    public Action<string>? Input { get; set; }

    /// <summary>Files pasted into the terminal (copied in a file manager): the SSH tab uploads them over SFTP.</summary>
    public Func<IReadOnlyList<string>, Task>? PasteFiles { get; set; }

    /// <summary>The SSH connection, once logged in (SFTP opens on it). Null for Telnet and serial.</summary>
    public SshSession? Ssh => _ssh;

    /// <summary>Sends straight to the channel, past broadcast.</summary>
    public void SendRaw(string data) => _chan?.Send(data);

    public TerminalView(SshSessionViewModel vm)
    {
        _vm = vm;
        Child = _web;
        _flush = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Render, (_, _) => Flush());
        _web.WebMessageReceived += OnWebMessage;
        _web.NavigationCompleted += async (_, e) =>
        {
            Debug($"page loaded: {e.IsSuccess}");
            if (Debugging)
                foreach (var probe in new[] { "location.href", "typeof Terminal", "typeof window.external", "typeof (window.external && window.external.invokeCSharpAction)", "typeof window.__rmHost", "typeof (window.webkit && window.webkit.messageHandlers.postAvWebViewMessage)", "document.scripts.length", "Array.from(document.scripts).map(s=>s.src).join(',')", "typeof window.Terminal", "typeof FitAddon" })
                    Debug($"{probe} = {await _web.InvokeScript(probe)}");
        };
        var page = Path.Combine(AppContext.BaseDirectory, "Assets", "terminal", "terminal.html");
        _web.Navigate(new Uri(new Uri(page).AbsoluteUri + "?host=av"));
        vm.Disposed += (_, _) => Close();
        vm.FocusRequested += () => { if (_termReady && vm.TakeFocus()) FocusTerminal(); };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && IsVisible) Post(new { t = "focus" }); };
        // SSH: the handshake and login start now, while the page is still loading.
        if (vm.Entry.Kind == EntryKind.Ssh) _ = StartEarlyAsync();
    }

    private async Task StartEarlyAsync()
    {
        try { await StartAsync(); }
        catch (Exception) when (_closing) { }
    }

    private Task<(uint Cols, uint Rows)> TerminalSize() => _termReady ? Task.FromResult((_cols, _rows)) : _termSize.Task;

    public void FocusTerminal()
    {
        _web.Focus();
        Post(new { t = "focus" });
    }

    private async void OnWebMessage(object? sender, WebMessageReceivedEventArgs e)
    {
        try { await HandleAsync(e.Body); }
        catch (Exception ex) when (_closing && ex is ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
        catch (Exception ex) { CrashLog.Write(ex, "terminal message"); }
    }

    private static readonly bool Debugging = Environment.GetEnvironmentVariable("REMOTEMAN_DEBUG") == "1";
    private static void Debug(string s) { if (Debugging) Console.Error.WriteLine("[terminal] " + s); }

    private async Task HandleAsync(string? body)
    {
        Debug("page says " + (body?.Length > 200 ? body[..200] : body));
        if (string.IsNullOrEmpty(body)) return;
        using var doc = JsonDocument.Parse(body);
        var m = doc.RootElement;
        switch (m.GetProperty("t").GetString())
        {
            case "ready":
                _termReady = true;
                if (_vm.TakeFocus()) FocusTerminal();
                Post(new { t = "config", copyOnSelect = _vm.Settings.CopyOnSelect, backspaceCtrlH = _vm.Settings.BackspaceCtrlH });
                _cols = (uint)m.GetProperty("cols").GetInt32(); _rows = (uint)m.GetProperty("rows").GetInt32();
                _vm.SetSize((int)_cols, (int)_rows);
                PostLook();
                TerminalPrefs.Changed += OnPrefsChanged;
                foreach (var early in _early) PostJson(early);
                _early.Clear();
                _termSize.TrySetResult((_cols, _rows));
                await StartAsync();
                break;
            case "data":
                if (Input is { } onInput) onInput(m.GetProperty("d").GetString() ?? "");
                else if (!_vm.InputLocked) _chan?.Send(m.GetProperty("d").GetString() ?? "");
                break;
            case "resize":
                _cols = (uint)m.GetProperty("cols").GetInt32(); _rows = (uint)m.GetProperty("rows").GetInt32();
                _chan?.Resize(_cols, _rows);
                _vm.SetSize((int)_cols, (int)_rows);
                break;
            case "shortcut":
                Shortcut?.Invoke(m.GetProperty("k").GetString() ?? "");
                break;
            case "prefs":
                TerminalPrefs.Save(m.GetProperty("d").GetRawText());
                break;
            case "copy":
                if (m.GetProperty("d").GetString() is { Length: > 0 } text && TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
                    await cb.SetTextAsync(text);
                break;
            case "paste":
                if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clip) break;
                if (await clip.TryGetTextAsync() is { Length: > 0 } paste)
                {
                    var data = paste.Replace("\r\n", "\r").Replace('\n', '\r');
                    if (Input is { } onPaste) onPaste(data);
                    else if (!_vm.InputLocked) _chan?.Send(data);
                }
                else if (PasteFiles is { } upload && await clip.TryGetFilesAsync() is { } files)
                {
                    var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
                    if (paths.Count > 0) await upload(paths);
                }
                break;
        }
    }

    private async Task StartAsync()
    {
        if (_chan is not null || _closing) return;
        var kind = _vm.Entry.Kind;
        if (kind != EntryKind.Ssh)
        {
            if (!_termReady) return;  // Telnet and serial open once the terminal knows its size.
            await StartPlainAsync(kind);
            return;
        }
        var ssh0 = new SshSession { KnownHostAs = _vm.KnownHostAs };
        _ssh = ssh0;
        _chan = ssh0;
        ssh0.Output += s => { Queue(s); _vm.Tail.Append(s); OnOutput(s); };
        ssh0.Info += s => Dispatcher.UIThread.Post(() => Post(new { t = "info", d = s }));
        ssh0.Closed += ex => Dispatcher.UIThread.Post(() =>
        {
            if (_closing || !ReferenceEquals(_ssh, ssh0)) return;
            Post(new { t = "info", d = ex is null ? "\r\n[session closed]" : $"\r\n[disconnected: {ex.Message}]" });
            _vm.StatusText = "SSH disconnected";
            _vm.Sender = null;
            EndLog();
            if (ex is not null && !TryReconnect()) _vm.ReportProblem(RemoteMan.Core.Networking.ConnectionProblem.FromException(ex, EntryKind.Ssh));
        });

        var fb = _vm.UsedFallback ? " (fallback)" : "";
        var targets = _vm.Endpoints ?? [_vm.Endpoint];
        Post(new { t = "info", d = $"Connecting to {targets[0]}{fb}…" });
        try
        {
            await ssh0.ConnectAsync(targets, _vm.Jumps, _vm.Credential, _vm.Settings, KnownHosts, TerminalSize);
            if (_closing || !ReferenceEquals(_ssh, ssh0)) { if (_closing) try { ssh0.Dispose(); } catch (Exception) { } return; }
            Post(new { t = "info", d = ssh0.NegotiatedSummary ?? "" });
            var via = _vm.Jumps.Count > 0 ? $" via {string.Join(" → ", _vm.Jumps.Select(j => j.Name))}" : "";
            if (_vm.Via is { } gw) via = $" ({gw})";
            var fwd = ssh0.ActiveForwards.Count > 0 ? $"  ·  {ssh0.ActiveForwards.Count} forward{(ssh0.ActiveForwards.Count == 1 ? "" : "s")}" : "";
            _vm.StatusText = $"SSH {ssh0.ConnectedEndpoint ?? _vm.Endpoint}{via}  {ssh0.NegotiatedSummary}{fwd}";
            _reconnects = 0;
            StartLogAndScript("\r");
            _vm.Sender = text => ssh0.Send(text);
            _vm.SendToTerminal = text =>
            {
                text = text.TrimEnd('\r', '\n').Replace("\r\n", "\r").Replace('\n', '\r');
                _chan?.Send(text.Contains('\r') ? "\x1b[200~" + text + "\x1b[201~" : text);
                Post(new { t = "focus" });
            };
            StartFlushing();
        }
        catch (Exception ex)
        {
            if (_closing || !ReferenceEquals(_ssh, ssh0)) return;
            Post(new { t = "info", d = $"Connection failed: {ex.Message}" });
            _vm.StatusText = "SSH failed";
            if (_reconnects > 0 && TryReconnect()) return;
            _vm.ReportProblem(RemoteMan.Core.Networking.ConnectionProblem.FromException(ex, kind));
        }
    }

    private async Task StartPlainAsync(EntryKind kind)
    {
        var label = kind == EntryKind.Serial ? "Serial" : "Telnet";
        try
        {
            if (kind == EntryKind.Serial)
            {
                var s = _vm.Entry.Serial ?? new SerialSettings();
                var serial = new SerialChannel { Encoding = TerminalEncoding.For(_vm.Settings.Encoding) };
                Hook(serial, label);
                Post(new { t = "info", d = $"Opening {s.PortName} at {s.BaudRate} baud…" });
                serial.Open(s);
                _chan = serial;
                _vm.StatusText = $"Serial {s.PortName}  {s.BaudRate} {s.DataBits}{s.Parity[0]}{(s.StopBits == "Two" ? 2 : 1)}";
            }
            else
            {
                var telnet = new TelnetChannel { Encoding = TerminalEncoding.For(_vm.Settings.Encoding) };
                Hook(telnet, label);
                Post(new { t = "info", d = $"Connecting to {_vm.Endpoint}…" });
                await telnet.ConnectAsync(_vm.Endpoint, _vm.Credential, _cols, _rows);
                if (_closing) { try { telnet.Dispose(); } catch (Exception) { } return; }
                _chan = telnet;
                _vm.StatusText = $"Telnet {_vm.Endpoint}";
            }
            var chan = _chan;
            _vm.Sender = text => chan.Send(text);
            _vm.SendToTerminal = text => { _chan?.Send(text.TrimEnd('\r', '\n').Replace("\r\n", "\r").Replace('\n', '\r')); Post(new { t = "focus" }); };
            StartFlushing();
            _reconnects = 0;
            StartLogAndScript("\r");
        }
        catch (Exception ex)
        {
            if (_closing) return;
            var hint = kind == EntryKind.Serial && ex is UnauthorizedAccessException
                ? " (on Linux, add yourself to the dialout group (Debian) or uucp group (Arch), then log in again)" : "";
            Post(new { t = "info", d = $"Connection failed: {ex.Message}{hint}" });
            _vm.StatusText = $"{label} failed";
            if (_reconnects > 0 && TryReconnect()) return;
            _vm.ReportProblem(RemoteMan.Core.Networking.ConnectionProblem.FromException(ex, kind));
        }
    }

    private void Hook(ITerminalChannel c, string label)
    {
        c.Output += s => { Queue(s); _vm.Tail.Append(s); OnOutput(s); };
        c.Info += s => Dispatcher.UIThread.Post(() => Post(new { t = "info", d = s }));
        c.Closed += ex => Dispatcher.UIThread.Post(() =>
        {
            if (_closing || _chan is not null && !ReferenceEquals(_chan, c)) return;
            Post(new { t = "info", d = ex is null ? "\r\n[session closed]" : $"\r\n[disconnected: {ex.Message}]" });
            _vm.StatusText = $"{label} disconnected";
            _vm.Sender = null;
            EndLog();
            if (ex is not null && !TryReconnect()) _vm.ReportProblem(RemoteMan.Core.Networking.ConnectionProblem.FromException(ex, _vm.Entry.Kind));
        });
    }

    // ---------------- output to the page ----------------

    private void Queue(string s)
    {
        bool first;
        lock (_pending) { first = _pending.Length == 0; _pending.Append(s); }
        if (first) Dispatcher.UIThread.Post(() => { if (_flushing && !_closing) _flush.Start(); });
    }

    private void StartFlushing()
    {
        _flushing = true;
        _flush.Start();
    }

    private void Flush()
    {
        string chunk;
        lock (_pending)
        {
            if (_pending.Length == 0) { _flush.Stop(); return; }
            chunk = _pending.ToString();
            _pending.Clear();
        }
        Post(new { t = "out", d = chunk });
    }

    public void Post(object message)
    {
        if (_closing) return;
        var json = JsonSerializer.Serialize(message);
        if (!_termReady) { _early.Add(json); return; }
        PostJson(json);
    }

    private void PostJson(string json)
    {
        if (_closing) return;
        // JSON is a JavaScript expression: the page's shim hands it to the same handler WebView2 messages go to.
        try { _ = _web.InvokeScript("window.__rmHost(" + json + ")"); }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
    }

    private void OnPrefsChanged() => Dispatcher.UIThread.Post(PostLook);

    private void PostLook()
    {
        var look = TerminalPrefs.Load();
        var st = _vm.Settings;
        if (!string.IsNullOrWhiteSpace(st.Theme)) look["theme"] = st.Theme;
        if (st.FontSize > 0) look["fontSize"] = st.FontSize;
        if (st.Scrollback > 0) look["scrollback"] = st.Scrollback;
        look.Remove("highlightRules");
        look["highlight"] = TerminalPrefs.HighlightRulesJson();
        PostJson("{\"t\":\"look\",\"d\":" + look.ToJsonString() + "}");
    }

    // ---------------- session log, login script, reconnect ----------------

    private void OnOutput(string s)
    {
        _vm.TapOutput(s);
        _script?.Feed(s);
        var log = _log;
        if (log is null) return;
        var text = RemoteMan.Core.Terminal.TerminalText.ForLog(s);
        if (text.Length == 0) return;
        lock (log)
        {
            var sb = new StringBuilder();
            foreach (var ch in text)
            {
                if (_logAtLineStart) { sb.Append(DateTime.Now.ToString("HH:mm:ss ")); _logAtLineStart = false; }
                sb.Append(ch);
                if (ch == '\n') _logAtLineStart = true;
            }
            try { log.Write(sb.ToString()); } catch (Exception) { }
        }
    }

    private void StartLogAndScript(string enter)
    {
        var st = _vm.Settings;
        if (st.LogSession && _log is null)
        {
            try
            {
                var folder = string.IsNullOrWhiteSpace(st.LogFolder)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RemoteMan logs")
                    : Environment.ExpandEnvironmentVariables(st.LogFolder);
                Directory.CreateDirectory(folder);
                var safe = string.Concat(_vm.Entry.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                var file = Path.Combine(folder, $"{safe}_{DateTime.Now:yyyy-MM-dd_HHmmss}.log");
                _log = new StreamWriter(file, append: true, new UTF8Encoding(false)) { AutoFlush = true };
                _log.WriteLine($"# {_vm.Entry.Name} ({_vm.Endpoint}) {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                _logAtLineStart = true;
                Post(new { t = "info", d = $"Logging to {file}" });
            }
            catch (Exception ex) { Post(new { t = "info", d = $"Session log not started: {ex.Message}" }); }
        }
        if (st.LoginScript is { Count: > 0 } steps)
        {
            var vm = _vm;
            _script = new RemoteMan.Core.Terminal.LoginScriptRunner(steps,
                t => RemoteMan.Core.Terminal.LoginScriptRunner.Expand(t, vm.FieldValues, () => vm.Credential.TotpCode, vm.Endpoint.Host, vm.Credential.UserName, vm.Entry.Name),
                text => _chan?.Send(text), enter);
            _script.Start();
        }
    }

    private void EndLog()
    {
        var log = _log;
        _log = null;
        _script = null;
        if (log is null) return;
        lock (log) { try { log.WriteLine(); log.WriteLine($"# closed {DateTime.Now:yyyy-MM-dd HH:mm:ss}"); log.Dispose(); } catch (Exception) { } }
    }

    private bool TryReconnect()
    {
        if (_closing || _vm.Entry.Kind == EntryKind.Serial) return false;
        var switched = GatewayService.Instance.JustRerouted;
        if (!switched && (!_vm.AutoReconnect || _reconnects >= 5)) return false;
        if (!switched) _reconnects++;
        var wait = switched ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(Math.Min(30, 3 * _reconnects));
        Post(new { t = "info", d = switched ? "Gateway switched: reconnecting…" : $"Reconnecting in {wait.TotalSeconds:0} s (try {_reconnects} of 5)…" });
        _vm.StatusText = "Reconnecting…";
        DispatcherTimer.RunOnce(async () =>
        {
            if (_closing) return;
            var old = _chan;
            _ssh = null; _chan = null;
            try { old?.Dispose(); } catch (Exception) { }
            if (await _vm.RerouteAsync())
                Post(new { t = "info", d = $"Reconnecting {(_vm.Via is { } via ? $"through {via}" : $"directly to {_vm.Endpoint}")}…" });
            if (_closing) return;
            await StartAsync();
        }, wait);
        return true;
    }

    private void Close()
    {
        if (_closing) return;
        _closing = true;
        _termSize.TrySetCanceled();
        EndLog();
        TerminalPrefs.Changed -= OnPrefsChanged;
        _vm.Sender = null;
        _vm.SendToTerminal = null;
        _flushing = false;
        _flush.Stop();
        _ssh?.Dispose();
        if (!ReferenceEquals(_chan, _ssh)) _chan?.Dispose();
        _ssh = null;
        _chan = null;
        Child = null;  // the web view lets go of WebKit once it leaves the tree
    }
}
