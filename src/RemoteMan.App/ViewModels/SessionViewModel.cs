using CommunityToolkit.Mvvm.ComponentModel;
using RemoteMan.Core.Model;
using RemoteMan.Core.Terminal;
using RemoteMan.Protocols;

namespace RemoteMan.App.ViewModels;

/// <summary>An open tab. The matching view (SSH/RDP/Web) is chosen by DataTemplate and kept alive while hidden.</summary>
public abstract partial class SessionViewModel : ObservableObject, IDisposable
{
    protected SessionViewModel(Entry entry, HostEndpoint endpoint, ResolvedCredential credential, bool usedFallback)
    {
        Entry = entry;
        Endpoint = endpoint;
        Credential = credential;
        UsedFallback = usedFallback;
        Title = entry.Name;
    }

    public Entry Entry { get; }

    /// <summary>Short id AI clients use for this tab over MCP (list_sessions, read_terminal).</summary>
    public string McpId { get; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>Colour stripe on the tab (entry's Misc > Tab colour); null = none.</summary>
    public System.Windows.Media.Brush? TabBrush => Entry.TabColor is { Length: > 0 } c
        && System.Windows.Media.ColorConverter.ConvertFromString(c) is System.Windows.Media.Color color
        ? new System.Windows.Media.SolidColorBrush(color) : null;

    /// <summary>The entry's custom fields by name, secrets decrypted (login scripts, copy).</summary>
    public IReadOnlyDictionary<string, string> FieldValues { get; set; } = new Dictionary<string, string>();

    /// <summary>Reconnect when the connection drops (Advanced > Connection).</summary>
    public bool AutoReconnect => Entry.Connection?.AutoReconnect ?? true;

    /// <summary>Opens in its own borderless full-screen window (not a tab).</summary>
    public bool FullScreen { get; set; }

    /// <summary>Things that live as long as the tab, e.g. the SSH tunnel an RDP session goes through.</summary>
    public List<IDisposable> Owned { get; } = new();
    public HostEndpoint Endpoint { get; private set; }
    /// <summary>Where the session really goes when <see cref="Endpoint"/> is a local tunnel: "10.0.0.5:3389 via bastion",
    /// "10.0.0.5:3389 via gateway school".</summary>
    public string? Via { get; set; }

    /// <summary>
    /// Picks the path again for where this PC is now (the entry's hosts directly, else its gateway site). Set for
    /// sessions that can go more than one way; the view calls <see cref="RerouteAsync"/> only after the connection
    /// dropped, never on a live one, so moving between on-site and off-site can't make a session hop back and forth.
    /// </summary>
    public Func<Task<SessionRoute?>>? Reroute { get; set; }

    /// <summary>Before a reconnect: switches to the path that works from here now. True when it changed.</summary>
    public async Task<bool> RerouteAsync()
    {
        if (Reroute is not { } reroute) return false;
        SessionRoute? r;
        try { r = await reroute(); }
        catch (Exception) { return false; }
        if (r is null || (r.Endpoint == Endpoint && r.Via == Via)) return false;
        Endpoint = r.Endpoint;
        Via = r.Via;
        OnRerouted(r);
        return true;
    }

    protected virtual void OnRerouted(SessionRoute route) { }
    public ResolvedCredential Credential { get; }
    public bool UsedFallback { get; }
    public virtual string KindTag => EntryNode.KindTagFor(Entry.Kind);
    /// <summary>Pinned tabs (the Dashboard) have no close button and stay in the left pane.</summary>
    public virtual bool IsPinned => false;
    /// <summary>False for tabs that aren't a connection (Dashboard, Overview): no presence, not reopened, not counted as open.</summary>
    public virtual bool IsConnection => true;
    /// <summary>The Overview tab: one reused tab that follows the selection, its title in italics.</summary>
    public virtual bool IsPreview => false;

    /// <summary>When this tab was last the active one (Environment.TickCount64): a click in the tree goes to the latest.</summary>
    internal long LastActivated { get; set; }

    [ObservableProperty] private string _title;
    /// <summary>True while this tab is the visible one in its pane (both panes can show one in split view).</summary>
    [ObservableProperty] private bool _isActive;
    /// <summary>0 = left pane, 1 = right pane (split view).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Column))] private int _pane;
    /// <summary>Grid column in the working area: moving panes only re-lays out the view, it never reconnects.</summary>
    public int Column => Pane == 0 ? 0 : 2;
    /// <summary>Broadcast typing is on and this tab gets what is typed in the group (amber mark on the tab).</summary>
    [ObservableProperty] private bool _isBroadcasting;
    /// <summary>The connection dropped and is being picked up again in the background (dimmed tab title).</summary>
    [ObservableProperty] private bool _isReconnecting;
    /// <summary>Shown in the status bar while this tab is active.</summary>
    [ObservableProperty] private string _statusText = "";
    /// <summary>Set while this session is shared with teammates (the amber bar above it).</summary>
    [ObservableProperty] private ShareBarViewModel? _share;
    /// <summary>Whether this kind of session can be shared (RDP and terminals).</summary>
    public virtual bool CanShare => false;

    /// <summary>The connection failed or dropped for a reason worth explaining (shown as a notice).</summary>
    public event Action<RemoteMan.Core.Networking.ConnectionProblem>? Failed;
    public void ReportProblem(RemoteMan.Core.Networking.ConnectionProblem? p) { if (p is not null) Failed?.Invoke(p); }

    /// <summary>The tab was just opened: the view puts the keyboard in the session (terminal, remote desktop, page)
    /// as soon as it can, so typing goes there without a click. Cleared once taken.</summary>
    public bool WantsFocus { get; private set; }
    public event Action? FocusRequested;
    public void RequestFocus() { WantsFocus = true; FocusRequested?.Invoke(); }
    /// <summary>True once per request, and only while the tab is the visible one.</summary>
    public bool TakeFocus()
    {
        if (!WantsFocus || !IsActive) return false;
        WantsFocus = false;
        return true;
    }

    public event EventHandler? CloseRequested;
    public void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>The view tears down its connection when this fires.</summary>
    public event EventHandler? Disposed;
    public void Dispose()
    {
        Disposed?.Invoke(this, EventArgs.Empty);
        foreach (var d in Owned) { try { d.Dispose(); } catch (Exception) { } }
        Owned.Clear();
        Closed?.Invoke(this);
    }

    /// <summary>After the tab is gone (runs the entry's "after closing" command).</summary>
    public event Action<SessionViewModel>? Closed;
}

/// <summary>Where a session connects: the endpoint, how it gets there ("… via gateway school") and the real host behind a tunnel.</summary>
public sealed record SessionRoute(HostEndpoint Endpoint, string? Via, HostEndpoint? Real);

public sealed class SshSessionViewModel(Entry e, HostEndpoint ep, ResolvedCredential c, bool fb) : SessionViewModel(e, ep, c, fb)
{
    public SshSettings Settings => Entry.Ssh ?? new SshSettings();

    /// <summary>The real host behind a gateway tunnel, for host key checks.</summary>
    public HostEndpoint? KnownHostAs { get; set; }

    protected override void OnRerouted(SessionRoute route) => KnownHostAs = route.Real;
    /// <summary>Hosts to try in order. Without a jump host this is just the probed <see cref="SessionViewModel.Endpoint"/>.</summary>
    public IReadOnlyList<HostEndpoint>? Endpoints { get; init; }

    /// <summary>Jump hosts, outermost first (empty = direct).</summary>
    public IReadOnlyList<RemoteMan.Protocols.Ssh.SshHop> Jumps { get; init; } = [];

    /// <summary>Set by the view once the shell is up; snippets use it to type into this session.</summary>
    internal Action<string>? Sender { get; set; }

    public bool IsConnected => Sender is not null;

    public bool Send(string text)
    {
        if (Sender is not { } send) return false;
        send(text);
        return true;
    }
    /// <summary>Recent terminal output as plain text, for AI clients over MCP (read_terminal).</summary>
    public TerminalTail Tail { get; } = new();

    /// <summary>Types text into the shell (set by the view once connected). Nothing is sent with Enter.</summary>
    public Action<string>? SendToTerminal { get; set; }

    public override bool CanShare => true;

    // ---- shared session hooks (set up by MainViewModel.Sharing, fed by the view) ----

    /// <summary>Everything the shell prints, as it arrives (for teammates watching).</summary>
    public event Action<string>? OutputTapped;
    internal void TapOutput(string s) => OutputTapped?.Invoke(s);

    /// <summary>Someone else has control: what you type here goes nowhere.</summary>
    public bool InputLocked { get; set; }

    /// <summary>The terminal's size in characters; teammates' terminals follow it.</summary>
    public (int Cols, int Rows) Size { get; private set; } = (80, 24);
    public event Action<int, int>? SizeChanged;
    internal void SetSize(int cols, int rows) { Size = (cols, rows); SizeChanged?.Invoke(cols, rows); }
}

public sealed class RdpSessionViewModel(Entry e, HostEndpoint ep, ResolvedCredential c, bool fb) : SessionViewModel(e, ep, c, fb)
{
    public RdpSettings Settings => Entry.Rdp ?? new RdpSettings();
    /// <summary>The RD Gateway's own login, when the entry picks one.</summary>
    public ResolvedCredential? GatewayCredential { get; init; }
    public override bool CanShare => true;

    /// <summary>The RDP control's window handle once the view made it (for sharing its rectangle).</summary>
    internal Func<IntPtr>? ControlHandle { get; set; }
}

/// <summary>SFTP and FTP entries: a file browser tab.</summary>
public sealed class FilesSessionViewModel(Entry e, HostEndpoint ep, ResolvedCredential c, bool fb) : SessionViewModel(e, ep, c, fb)
{
    public SshSettings Ssh => Entry.Ssh ?? new SshSettings();
    public FtpSettings Ftp => Entry.Ftp ?? new FtpSettings();
}

public sealed class WebSessionViewModel(Entry e, HostEndpoint ep, ResolvedCredential c, bool fb) : SessionViewModel(e, ep, c, fb)
{
    /// <summary>The gateway site's web proxy on 127.0.0.1 this tab's browser uses (null: none, straight out).</summary>
    public int? ProxyPort { get; init; }
    public string? GatewaySite { get; init; }

    /// <summary>Proxmox console tabs have no web settings: no form filling, certificate errors per the entry.</summary>
    public WebSettings Settings => Entry.Web ?? (Entry.Kind == EntryKind.Proxmox
        ? new WebSettings { AutoFill = false, AutoSubmit = false, IgnoreCertificateErrors = Entry.Proxmox?.IgnoreCertificateErrors ?? true }
        : new WebSettings());

    /// <summary>The entry URL, with its host swapped for the endpoint that answered (fallback support).</summary>
    public string Url
    {
        get
        {
            if (Entry.Kind == EntryKind.Proxmox) return RemoteMan.Protocols.Proxmox.ProxmoxConsole.ConsoleUrl(Endpoint, Entry.Proxmox ?? new ProxmoxSettings());
            var url = WebSettings.NormalizeUrl(Settings.Url);
            return RemoteMan.Core.Networking.WebEndpoints.UrlFor(url, Endpoint) ?? url;
        }
    }
}
