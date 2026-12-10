using Avalonia.Input.Platform;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Integrations.Zabbix;
using RemoteMan.Core.Model;
using RemoteMan.Core.Security;
using RemoteMan.Core.Storage;

namespace RemoteMan.Desktop.Views.Editor;

public sealed partial class HostRow : ObservableObject
{
    [ObservableProperty] private string _host = "";
    [ObservableProperty] private string _port = "";
    [ObservableProperty] private string _role = "";
}

/// <summary>One port forward row on the Advanced tab.</summary>
public sealed partial class ForwardRow : ObservableObject
{
    public static IReadOnlyList<string> Kinds { get; } = ["Local", "Remote", "SOCKS"];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasDestination))] private string _kind = "Local";
    [ObservableProperty] private string _listenHost = "127.0.0.1";
    [ObservableProperty] private string _listenPort = "";
    [ObservableProperty] private string? _destHost;
    [ObservableProperty] private string _destPort = "";
    [ObservableProperty] private bool _enabled = true;
    public bool HasDestination => Kind != "SOCKS";

    public static ForwardRow From(PortForward f) => new()
    {
        Kind = f.Kind switch { ForwardKind.Remote => "Remote", ForwardKind.Dynamic => "SOCKS", _ => "Local" },
        ListenHost = f.ListenHost, ListenPort = f.ListenPort > 0 ? f.ListenPort.ToString() : "", DestHost = f.DestHost,
        DestPort = f.DestPort > 0 ? f.DestPort.ToString() : "", Enabled = f.Enabled,
    };

    public PortForward? ToForward() => !int.TryParse(ListenPort, out var lp) || lp <= 0 ? null : new PortForward
    {
        Kind = Kind switch { "Remote" => ForwardKind.Remote, "SOCKS" => ForwardKind.Dynamic, _ => ForwardKind.Local },
        ListenHost = string.IsNullOrWhiteSpace(ListenHost) ? "127.0.0.1" : ListenHost.Trim(), ListenPort = lp,
        DestHost = HasDestination && !string.IsNullOrWhiteSpace(DestHost) ? DestHost.Trim() : null,
        DestPort = HasDestination && int.TryParse(DestPort, out var dp) ? dp : 0, Enabled = Enabled,
    };
}

/// <summary>One "wait for / then type" step of a login script.</summary>
public sealed partial class StepRow : ObservableObject
{
    [ObservableProperty] private string? _waitFor;
    [ObservableProperty] private string? _send;
}

/// <summary>A custom field. A stored secret stays encrypted (and hidden) until "show" is pressed.</summary>
public sealed partial class FieldRow : ObservableObject
{
    private readonly Func<string, string> _unprotect;
    public FieldRow(Func<string, string> unprotect) => _unprotect = unprotect;
    /// <summary>The encrypted value as saved; null for a new or plain field.</summary>
    public string? Stored { get; init; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _value;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowValue), nameof(HideValue))] private bool _secret;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowValue), nameof(HideValue))] private bool _revealed;
    public bool ShowValue => !Secret || Stored is null || Revealed;
    public bool HideValue => !ShowValue;

    public void Reveal()
    {
        if (Stored is not null && !Revealed) { try { Value = _unprotect(Stored); } catch (Exception) { Value = ""; } }
        Revealed = true;
    }

    partial void OnSecretChanged(bool value) { if (!value) Reveal(); }
}

/// <summary>Edits an <see cref="Entry"/> in place; the caller saves it on OK.</summary>
public partial class EntryEditorWindow : Window
{
    private readonly Entry _e;
    private readonly ISecretProtector _protector;
    private readonly ObservableCollection<HostRow> _hosts = new();
    private readonly EntryStore _store;
    public sealed record CredChoice(Guid Id, string Name) { public override string ToString() => Name; }
    public sealed record JumpChoice(Guid? Id, string Name) { public override string ToString() => Name; }
    public sealed record BrowserChoice(BrowserKind Kind, string Label) { public override string ToString() => Label; }
    public sealed record LoginChoice(LoginSource Source, string Name) { public override string ToString() => Name; }
    /// <summary>A combo box item: the stored value and the words shown for it.</summary>
    public sealed record Opt(object Value, string Label) { public override string ToString() => Label; }
    private readonly ObservableCollection<ForwardRow> _forwards = new();
    private readonly ObservableCollection<StepRow> _steps = new();
    private readonly ObservableCollection<FieldRow> _fields = new();
    private readonly Avalonia.Threading.DispatcherTimer _totpTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? _tabColor;
    private bool _loaded;
    /// <summary>Set on OK when "Save as a reusable credential too" was ticked: the caller saves it first.</summary>
    public Entry? NewCredential { get; private set; }
    private string? _certBase64;
    private ZabbixSnapshot? _zabbix;
    private string? _zabbixHostId;

    /// <summary>Editing a template's settings: no name or host needed, a "{host}" URL is fine, no credential is split off.</summary>
    public bool TemplateMode { get; init; }
    /// <summary>Replaces the heading, e.g. "New SSH entry from template Cisco IOS switch".</summary>
    public string? TemplateHeading { get; init; }

    /// <summary>Latest Zabbix data; when set, connection entries get a Zabbix section with the link picker.</summary>
    public ZabbixSnapshot? Zabbix
    {
        get => _zabbix;
        set { _zabbix = value; ShowZabbix(); }
    }

    /// <summary>For the XAML loader only.</summary>
    public EntryEditorWindow() { InitializeComponent(); _e = new Entry(); _store = null!; _protector = null!; }

    public EntryEditorWindow(Entry entry, EntryStore store, ISecretProtector protector)
    {
        InitializeComponent();
        foreach (var t in Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(this).OfType<TextBox>()) t.Text ??= "";
        _e = entry;
        _store = store;
        _protector = protector;
        var kind = entry.Kind;
        Heading.Text = (entry.Revision == 0 ? "New " : "Edit ") + kind.ToString().ToLowerInvariant() + (entry.Name.Length > 0 ? $": {entry.Name}" : "");
        var editing = store.PresenceFor(entry.Id).Where(p => p.State == PresenceState.Editing).Select(p => p.User).ToList();
        OthersEditing.Text = editing.Count > 0 ? $"{string.Join(", ", editing)} also editing" : "";
        if (entry.Revision > 0)
        {
            var created = entry.CreatedAt is { } createdAt ? $"Created {createdAt.ToLocalTime():g}{(entry.CreatedBy is { } cb ? " by " + cb : "")}" : null;
            var modified = $"Modified {entry.UpdatedAt.ToLocalTime():g}{(entry.UpdatedBy is { } ub ? " by " + ub : "")}";
            History.Text = string.Join("  ·  ", new[] { created, modified }.Where(x => x is not null));
            ToolTip.SetTip(History, History.Text + $"\nRevision {entry.Revision}");
        }

        NameBox.Text = entry.Name;
        UpdateIconPreview();
        TagsBox.Text = entry.Tags;
        _zabbixHostId = entry.ZabbixHostId;

        var connectable = entry.IsConnectable;
        var folder = kind == EntryKind.Folder;
        Show(HostsGroup, connectable && kind != EntryKind.Serial);
        Show(UrlLabel, kind == EntryKind.Web); Show(UrlBox, kind == EntryKind.Web);
        var hasLogin = connectable || folder;
        Show(CredLabel, hasLogin); Show(LoginBox, hasLogin);
        Show(SerialGroup, kind == EntryKind.Serial);
        Show(ProxmoxGroup, kind == EntryKind.Proxmox);

        var serial = entry.Serial ?? new SerialSettings();
        var ports = RemoteMan.Protocols.Terminal.SerialChannel.PortNames().ToList();
        if (!ports.Contains(serial.PortName)) ports.Insert(0, serial.PortName);
        SerialPortBox.ItemsSource = ports; SerialPortBox.Text = serial.PortName;
        SerialBaudBox.ItemsSource = new[] { "1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200" }; SerialBaudBox.Text = serial.BaudRate.ToString();
        SerialDataBox.ItemsSource = new[] { 8, 7, 6, 5 }; SerialDataBox.SelectedItem = serial.DataBits;
        SerialParityBox.ItemsSource = new[] { "None", "Even", "Odd", "Mark", "Space" }; SerialParityBox.SelectedItem = serial.Parity;
        SerialStopBox.ItemsSource = new[] { "One", "OnePointFive", "Two" }; SerialStopBox.SelectedItem = serial.StopBits;
        SerialFlowBox.ItemsSource = new[] { "None", "XOnXOff", "RequestToSend" }; SerialFlowBox.SelectedItem = serial.FlowControl;
        var ftp = entry.Ftp ?? new FtpSettings();
        FtpTls.IsChecked = ftp.UseTls; FtpIgnoreCert.IsChecked = ftp.IgnoreCertificateErrors; FtpStart.Text = ftp.StartFolder;
        var pve = entry.Proxmox ?? new ProxmoxSettings();
        PveNode.Text = pve.Node; PveVmId.Text = pve.VmId.ToString(); PveContainer.IsChecked = pve.Container; PveIgnoreCert.IsChecked = pve.IgnoreCertificateErrors;
        var ps = entry.PowerShell ?? new PowerShellSettings();
        PsSsl.IsChecked = ps.UseSsl; PsConfig.Text = ps.ConfigurationName;
        if (kind == EntryKind.Web) HostsGroup.Header = "Fallback hosts (optional; the URL's host is used when empty)";

        foreach (var h in entry.Endpoints) _hosts.Add(new HostRow { Host = h.Host, Port = h.Port > 0 ? h.Port.ToString() : "" });
        if (_hosts.Count == 0 && kind != EntryKind.Web) _hosts.Add(new HostRow { Port = Entry.DefaultPort(kind).ToString() });
        HostsList.ItemsSource = _hosts;
        Renumber();

        // Login source, like RDM: none, inherited from the folder, a saved credential, SSO, or typed in here.
        var creds = store.Entries.Where(x => x.Kind == EntryKind.Credential).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => new CredChoice(x.Id, x.Name)).ToList();
        CredBox.ItemsSource = creds;
        CredBox.SelectedItem = creds.FirstOrDefault(c => c.Id == entry.CredentialId) ?? creds.FirstOrDefault();
        var parentLogin = entry.ParentId is { } pid && store.Get(pid) is { } parent ? Describe(store.ResolveLogin(parent)) : null;
        var logins = new List<LoginChoice>
        {
            new(LoginSource.None, kind == EntryKind.Folder ? "None" : "None (ask when connecting)"),
            new(LoginSource.Inherited, parentLogin is null ? "Inherited from folder" : $"Inherited from folder ({parentLogin})"),
            new(LoginSource.Saved, "Saved credential"),
        };
        // Single sign-on: RDP (CredSSP default credentials) and web (Kerberos/NTLM, Entra ID); folders pass it on.
        if (kind is EntryKind.Rdp or EntryKind.Web or EntryKind.Folder or EntryKind.PowerShell || entry.Login == LoginSource.WindowsLogin)
            logins.Add(new(LoginSource.WindowsLogin, OperatingSystem.IsWindows() ? "My Windows login (SSO)" : "My Windows login (SSO, Windows only)"));
        logins.Add(new(LoginSource.Embedded, "Typed in this entry"));
        LoginBox.ItemsSource = logins;
        LoginBox.SelectedItem = logins.FirstOrDefault(l => l.Source == entry.Login) ?? logins[0];

        var c = entry.Credential ?? new CredentialData { Type = kind is EntryKind.Ssh or EntryKind.Sftp ? CredentialType.SshKey : CredentialType.Password };
        UserBox.Text = c.UserName;
        DomainBox.Text = c.Domain;
        KeyPathBox.Text = c.PrivateKeyPath;
        KeyFromDisk.IsChecked = !string.IsNullOrWhiteSpace(c.PrivateKeyPath);
        AskPasswordBox.IsChecked = c.AskPassword;
        NotesBox.Text = c.Notes;
        CertBox.Text = c.ProtectedCertificate is null ? "" : "(stored)";
        (c.Type switch { CredentialType.SshKey => TypeKey, CredentialType.Certificate => TypeCert, CredentialType.Secret => TypeSecret, _ => TypePassword }).IsChecked = true;
        Show(SaveAsCredential, kind != EntryKind.Credential);
        OnKeyFromDisk(this, new RoutedEventArgs());
        UpdateLoginUi();

        LoadMisc(entry);
        LoadAdvanced(entry, store);

        var s = entry.Ssh ?? new SshSettings();
        var jumps = new List<JumpChoice> { new(null, "None (direct)") };
        jumps.AddRange(store.Entries.Where(x => x.Kind == EntryKind.Ssh && x.Id != entry.Id).OrderBy(x => x.Name)
            .Select(x => new JumpChoice(x.Id, $"{x.Name} ({x.Endpoints.FirstOrDefault()?.ToString() ?? "no host"})")));
        JumpBox.ItemsSource = jumps;
        JumpBox.SelectedItem = jumps.FirstOrDefault(j => j.Id == s.JumpHostId) ?? jumps[0];

        var w = entry.Web ?? new WebSettings();
        UrlBox.Text = w.Url;
        var browsers = new List<BrowserChoice>
        {
            new(BrowserKind.Embedded, "Built-in (in a tab)"),
            new(BrowserKind.Edge, "Edge (separate window)"),
            new(BrowserKind.Chrome, "Chrome (separate window)"),
            new(BrowserKind.Brave, "Brave (separate window)"),
            new(BrowserKind.SystemDefault, "Default browser (separate window)"),
        };
        WebBrowser.ItemsSource = browsers; WebBrowser.DisplayMemberBinding = new Avalonia.Data.Binding(nameof(BrowserChoice.Label));
        WebBrowser.SelectedItem = browsers.FirstOrDefault(b => b.Kind == w.Browser) ?? browsers[0];
        WebAutoFill.IsChecked = w.AutoFill; WebAutoSubmit.IsChecked = w.AutoSubmit; WebFillTotp.IsChecked = w.FillTotp;
        WebPreset.ItemsSource = new[] { "Automatic" }.Concat(RemoteMan.Protocols.Web.AutoFillScript.Presets.Select(p => p.Name)).Append("Custom").ToList();
        WebUserSel.Text = w.UserFieldSelector; WebPassSel.Text = w.PasswordFieldSelector; WebSubmitSel.Text = w.SubmitSelector;
        MatchWebPreset();

        var v = entry.Vnc ?? new VncSettings();
        VncViewerBox.ItemsSource = Enum.GetValues<VncViewer>(); VncViewerBox.SelectedItem = v.Viewer; VncViewOnly.IsChecked = v.ViewOnly;

        ShowSections(entry);
        AdvancedPage.AddHandler(Avalonia.Controls.Primitives.ToggleButton.IsCheckedChangedEvent, (_, _) => UpdateSummaries(), Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        AdvancedPage.AddHandler(TextBox.TextChangedEvent, (_, _) => UpdateSummaries(), Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        AdvancedPage.AddHandler(Avalonia.Controls.Primitives.SelectingItemsControl.SelectionChangedEvent, (_, _) => UpdateSummaries(), Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        _forwards.CollectionChanged += (_, _) => UpdateSummaries();
        _steps.CollectionChanged += (_, _) => UpdateSummaries();
        _fields.CollectionChanged += (_, _) => UpdateSummaries();
        _totpTimer.Tick += (_, _) => UpdateTotp();
        HookTotpPaste();
        Closed += (_, _) => _totpTimer.Stop();
        Loaded += (_, _) => { _loaded = true; UpdateSummaries(); UpdateTotp(); _totpTimer.Start(); NameBox.Focus(); NameBox.SelectAll(); };
        Loaded += (_, _) => ApplyTemplateUi();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.G && e.KeyModifiers == Avalonia.Input.KeyModifiers.Control
                && GeneratePasswordButton.IsVisible) { OnGeneratePassword(this, e); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private void ApplyTemplateUi()
    {
        if (TemplateHeading is { Length: > 0 } h) Heading.Text = h;
        if (!TemplateMode) return;
        Show(SaveAsCredential, false);
        SaveAsCredential.IsChecked = false;
        NameBox.Text = "";
        NameBox.IsEnabled = false;
        ToolTip.SetTip(NameBox, "The name is typed when you use the template");
        History.Text = "Leave the host empty (or {host} in the URL). Everything else here is filled in for new entries.";
        (_e.Kind == EntryKind.Web ? UrlBox : TagsBox).Focus();
    }

    private void ShowZabbix()
    {
        Show(SecZabbix, _zabbix is not null && _e.IsConnectable);
        UpdateAdvancedTab();
        if (_zabbix is null) return;
        var host = _zabbixHostId is { } id ? _zabbix.Matcher.GetHost(id) : null;
        if (host is not null) ZabbixCurrent.Text = $"Linked: {host.DisplayName} (hostid {host.HostId})";
        else if (_zabbixHostId is null && _zabbix.Matcher.Match(_e) is { } m) ZabbixCurrent.Text = $"Matched automatically: {m.Host.DisplayName} ({m.Reason})";
        else ZabbixCurrent.Text = _zabbixHostId is null ? "Not linked" : "Linked host no longer exists in Zabbix";
        ZabbixUnlink.IsEnabled = _zabbixHostId is not null;
    }

    private void OnZabbixLink(object sender, RoutedEventArgs e)
    {
        if (_zabbix is null) return;
        var probe = EntryStore.Clone(_e);
        probe.Name = NameBox.Text.Trim();
        probe.ZabbixHostId = _zabbixHostId;
        probe.Endpoints = _hosts.Where(h => !string.IsNullOrWhiteSpace(h.Host)).Select(h => new HostEndpoint(h.Host.Trim())).ToList();
        var dlg = new ZabbixLinkWindow(_zabbix, probe);
        if (Dialogs.RunModal<bool?>(dlg, this) != true) return;
        _zabbixHostId = dlg.ChosenHostId;
        ShowZabbix();
    }

    private void OnZabbixUnlink(object sender, RoutedEventArgs e)
    {
        _zabbixHostId = null;
        ShowZabbix();
    }

    /// <summary>Shows the route, e.g. "this PC → bastion → pve-01", and warns about loops.</summary>
    private void OnJumpChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_store is null) return;
        var names = new List<string>();
        var seen = new HashSet<Guid> { _e.Id };
        var next = (JumpBox.SelectedItem as JumpChoice)?.Id;
        while (next is { } id)
        {
            if (!seen.Add(id)) { JumpPath.Text = "These jump hosts point at each other in a loop."; return; }
            var hop = _store.Get(id);
            if (hop is null) break;
            names.Insert(0, hop.Name);
            next = hop.Ssh?.JumpHostId;
        }
        var target = string.IsNullOrWhiteSpace(NameBox.Text) ? "this entry" : NameBox.Text.Trim();
        JumpPath.Text = names.Count == 0 ? "" : $"this computer → {string.Join(" → ", names)} → {target}";
    }

    private void UpdateIconPreview()
    {
        var tag = _e.Kind == EntryKind.Folder ? "DIR" : RemoteMan.App.ViewModels.EntryNode.KindTagFor(_e.Kind);
        IconPreview.Source = RemoteMan.Desktop.Platform.AvaloniaIcons.Render(_e.Icon, _e.IconColor, tag);
    }

    private void OnChangeIcon(object sender, RoutedEventArgs e)
    {
        _e.Name = NameBox.Text.Trim().Length > 0 ? NameBox.Text.Trim() : _e.Name;
        if (!EntryIconPicker.Show(this, _e, out var icon, out var color)) return;
        _e.Icon = icon; _e.IconColor = color;
        UpdateIconPreview();
    }

    private static void Show(Control el, bool visible) => el.IsVisible = visible;

    private void Renumber()
    {
        // A web entry's primary is its URL, so every row here is a fallback.
        var web = _e.Kind == EntryKind.Web;
        for (var i = 0; i < _hosts.Count; i++) _hosts[i].Role = web ? $"Fallback {i + 1}" : i == 0 ? "Primary" : $"Fallback {i}";
    }

    private static string? Describe((LoginSource Source, Entry? Holder) r) => r.Source switch
    {
        LoginSource.WindowsLogin => "Windows login",
        LoginSource.Saved => r.Holder?.Name,
        LoginSource.Embedded => r.Holder?.Credential?.UserName is { Length: > 0 } u ? u : "typed in",
        _ => null,
    };

    private CredentialType SelectedType =>
        TypeKey.IsChecked == true ? CredentialType.SshKey :
        TypeCert.IsChecked == true ? CredentialType.Certificate :
        TypeSecret.IsChecked == true ? CredentialType.Secret : CredentialType.Password;

    private LoginSource SelectedLogin => (LoginBox.SelectedItem as LoginChoice)?.Source ?? LoginSource.None;

    private void OnLoginChanged(object sender, SelectionChangedEventArgs e) => UpdateLoginUi();
    private void OnCredTypeChanged(object sender, RoutedEventArgs e) => UpdateLoginUi();

    private string? _generated;

    /// <summary>The key button (or Ctrl+G) next to Password: pick one from the generator and it goes straight into the box.</summary>
    private void OnGeneratePassword(object sender, RoutedEventArgs e)
    {
        var gen = new PasswordGeneratorWindow(this);
        if (Dialogs.RunModal<bool?>(gen, this) != true || gen.Result is not { } pw) return;
        _generated = pw;
        PasswordBox.Text = pw;
        var strength = RemoteMan.Core.Security.PasswordGenerator.Label(RemoteMan.Core.Security.PasswordGenerator.Rate(gen.ResultBits));
        GeneratedHint.Text = $"✓ Generated · {pw.Length} characters · {strength} · saved when you press OK";
        GeneratedHint.IsVisible = true;
        PasswordBox.Focus();
    }

    private void OnPasswordTyped(object sender, RoutedEventArgs e)
    {
        if (_generated is not null && PasswordBox.Text != _generated) { _generated = null; GeneratedHint.IsVisible = false; }
    }

    private void UpdateLoginUi()
    {
        if (!IsInitialized || LoginBox is null) return;
        var isCred = _e.Kind == EntryKind.Credential;
        var login = SelectedLogin;
        Show(CredBox, !isCred && login == LoginSource.Saved);
        Show(CredGroup, isCred || login == LoginSource.Embedded);
        LoginHint.Text = isCred ? "" : login switch
        {
            LoginSource.None => _e.Kind == EntryKind.Folder ? "" : "The server asks for the user name and password when you connect.",
            LoginSource.Inherited => "Uses the folder's login. Change it once on the folder and every entry in it follows.",
            LoginSource.Saved => CredBox.Items.Count == 0 ? "No saved credentials yet. Create one with New > Credential." : "Same as Ctrl+click on a credential in the tree.",
            LoginSource.WindowsLogin => "Signs in as whoever runs RemoteMan. Nothing is stored.",
            _ => "",
        };
        Show(LoginHint, LoginHint.Text.Length > 0);

        var t = SelectedType;
        Show(UserRow, t is CredentialType.Password or CredentialType.SshKey);
        Show(DomainRow, t == CredentialType.Password);
        Show(KeyRow, t == CredentialType.SshKey);
        Show(PassphraseRow, t == CredentialType.SshKey);
        Show(CertRow, t == CredentialType.Certificate);
        Show(CertInfo, t == CredentialType.Certificate && CertInfo.Text.Length > 0);
        Show(PasswordRow, t is CredentialType.Password or CredentialType.Certificate or CredentialType.Secret);
        Show(GeneratePasswordButton, t is CredentialType.Password or CredentialType.Secret);
        if (t is not (CredentialType.Password or CredentialType.Secret)) Show(GeneratedHint, false);
        PasswordLabel.Text = t switch { CredentialType.Secret => "Secret", CredentialType.Certificate => "Password", _ => "Password" };
        Show(AskPasswordBox, t == CredentialType.Password);
        Show(TotpRow, t is CredentialType.Password or CredentialType.SshKey);
        Show(TotpTools, t is CredentialType.Password or CredentialType.SshKey);
        Show(NotesRow, t == CredentialType.Secret || isCred);
    }

    private void OnKeyFromDisk(object sender, RoutedEventArgs e)
    {
        if (KeyPathRow is null) return;
        var disk = KeyFromDisk.IsChecked == true;
        Show(KeyPathRow, disk);
        KeyBox.IsEnabled = !disk;
    }

    private async void OnBrowseKeyPath(object sender, RoutedEventArgs e)
    {
        var f = await Dialogs.PickFileAsync(this, "SSH private key", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"));
        if (f is not null) KeyPathBox.Text = f;
    }

    private async void OnImportKey(object sender, RoutedEventArgs e)
    {
        var f = await Dialogs.PickFileAsync(this, "Import SSH private key", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"));
        if (f is null) return;
        KeyBox.Text = System.IO.File.ReadAllText(f);
        KeyFromDisk.IsChecked = false;
    }

    private void OnGenerateKey(object sender, RoutedEventArgs e)
    {
        var (priv, pub) = RemoteMan.Protocols.Ssh.SshKeys.GenerateRsa($"{Environment.UserName}@remoteman");
        KeyBox.Text = priv;
        KeyFromDisk.IsChecked = false;
        _ = Clipboard?.SetTextAsync(pub);
        Dialogs.Info("New key created", "The public key is on the clipboard. Add it to ~/.ssh/authorized_keys on the server, then press OK here to save the entry.\n\n" + pub, this);
    }

    private void OnCopyPublicKey(object sender, RoutedEventArgs e)
    {
        try
        {
            var key = KeyFromDisk.IsChecked == true ? System.IO.File.ReadAllText(Environment.ExpandEnvironmentVariables(KeyPathBox.Text))
                : KeyBox.Text.Trim().Length > 0 ? KeyBox.Text
                : _e.Credential?.ProtectedPrivateKey is { } stored ? _protector.Unprotect(stored) : null;
            if (key is null) { Dialogs.Info("No key yet", "Paste, import or generate a key first.", this); return; }
            var pass = PassphraseBox.Text.Length > 0 ? PassphraseBox.Text
                : _e.Credential?.ProtectedPassphrase is { } pp ? _protector.Unprotect(pp) : null;
            _ = Clipboard?.SetTextAsync(RemoteMan.Protocols.Ssh.SshKeys.PublicKeyLine(key, pass, UserBox.Text.Trim().Length > 0 ? UserBox.Text.Trim() : "remoteman"));
            Heading.Text = "Public key copied";
        }
        catch (Exception ex) { Dialogs.Error("Couldn't read the key", ex.Message, this); }
    }

    private async void OnBrowseCert(object sender, RoutedEventArgs e)
    {
        var f = await Dialogs.PickFileAsync(this, "Client certificate", null, ("Certificates", ["*.pfx", "*.p12"]), ("All files", ["*"]));
        if (f is null) return;
        var bytes = System.IO.File.ReadAllBytes(f);
        _certBase64 = Convert.ToBase64String(bytes);
        CertBox.Text = System.IO.Path.GetFileName(f);
        try
        {
            using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(bytes, PasswordBox.Text.Length > 0 ? PasswordBox.Text : null);
            CertInfo.Text = $"Issued to {cert.Subject}, expires {cert.NotAfter:yyyy-MM-dd}";
        }
        catch { CertInfo.Text = "Enter the certificate's password to check it."; }
        UpdateLoginUi();
    }

    /// <summary>
    /// Tidies each host row ("https://10.0.0.5:8443/" becomes host 10.0.0.5, port 8443) and stops the save,
    /// with a note under the list, when a host is not a host name or IP address or a port is out of range.
    /// </summary>
    private bool ValidateHosts()
    {
        HostsError.IsVisible = false;
        foreach (var row in _hosts)
        {
            var portText = row.Port.Trim();
            var port = 0;
            if (portText.Length > 0 && (!int.TryParse(portText, out port) || port is < 1 or > 65535))
                return HostError(row, $"Port \"{portText}\" isn't a number from 1 to 65535.");
            if (string.IsNullOrWhiteSpace(row.Host)) continue;
            if (RemoteMan.Core.Networking.EndpointResolver.Clean(new HostEndpoint(row.Host, port)) is not { } ep)
                return HostError(row, $"\"{row.Host.Trim()}\" isn't a host name or IP address. Type just the address, like 10.0.0.5 or server.lab, and put the port in the port box.");
            row.Host = ep.Host;
            row.Port = ep.Port > 0 ? ep.Port.ToString() : "";
        }
        return true;
    }

    private bool HostError(HostRow row, string message)
    {
        HostsError.Text = $"{row.Role}: {message}";
        HostsError.IsVisible = true;
        TabGeneral.IsChecked = true;
        return false;
    }

    private void OnAddHost(object sender, RoutedEventArgs e)
    {
        // A web fallback with no port uses the URL's port.
        _hosts.Add(new HostRow { Port = _e.Kind == EntryKind.Web ? "" : _hosts.LastOrDefault()?.Port ?? Entry.DefaultPort(_e.Kind).ToString() });
        Renumber();
    }

    private void OnRemoveHost(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HostRow row) { _hosts.Remove(row); Renumber(); }
    }

    private void OnMoveUp(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HostRow row && _hosts.IndexOf(row) is > 0 and var i) { _hosts.Move(i, i - 1); Renumber(); }
    }

    private bool _settingPreset;

    /// <summary>Picks the preset that matches the three selectors, Automatic when all are empty, otherwise Custom.</summary>
    private void MatchWebPreset()
    {
        if (WebPreset.ItemsSource is null) return;
        string T(TextBox b) => b.Text.Trim();
        var name = T(WebUserSel).Length + T(WebPassSel).Length + T(WebSubmitSel).Length == 0 ? "Automatic"
            : RemoteMan.Protocols.Web.AutoFillScript.Presets.FirstOrDefault(p => p.User == T(WebUserSel) && p.Password == T(WebPassSel) && p.Submit == T(WebSubmitSel)).Name ?? "Custom";
        _settingPreset = true;
        WebPreset.SelectedItem = name;
        _settingPreset = false;
    }

    private void OnWebSelectorChanged(object sender, TextChangedEventArgs e)
    {
        if (!_settingPreset) MatchWebPreset();
    }

    private void OnWebPreset(object sender, SelectionChangedEventArgs e)
    {
        if (_settingPreset || WebPreset.SelectedItem is not string name || name == "Custom") return;
        _settingPreset = true;
        if (name == "Automatic") { WebUserSel.Text = ""; WebPassSel.Text = ""; WebSubmitSel.Text = ""; }
        else
        {
            var p = RemoteMan.Protocols.Web.AutoFillScript.Presets.FirstOrDefault(x => x.Name == name);
            if (p.Name is not null) { WebUserSel.Text = p.User; WebPassSel.Text = p.Password; WebSubmitSel.Text = p.Submit; }
        }
        _settingPreset = false;
    }

    private void OnPickFields(object sender, RoutedEventArgs e)
    {
        var url = WebSettings.NormalizeUrl(UrlBox.Text);
        if (!Uri.TryCreate(url, UriKind.Absolute, out _)) { UrlBox.Focus(); return; }
        if (FieldPickerWindow.Pick(this, url, WebIgnoreCert.IsChecked == true) is not { } f) return;
        _settingPreset = true;
        WebUserSel.Text = f.User; WebPassSel.Text = f.Password; WebSubmitSel.Text = f.Submit;
        _settingPreset = false;
        MatchWebPreset();
        WebAutoFill.IsChecked = true;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        // A URL from a template still says {host}: select it so typing the address replaces it.
        if (!TemplateMode && _e.Kind == EntryKind.Web && UrlBox.Text.IndexOf(EntryTemplates.HostPlaceholder, StringComparison.Ordinal) is var at and >= 0)
        {
            TabGeneral.IsChecked = true;
            UrlBox.Focus();
            UrlBox.SelectionStart = at; UrlBox.SelectionEnd = at + EntryTemplates.HostPlaceholder.Length;
            return;
        }
        if (_e.IsConnectable && !ValidateHosts()) return;
        if (TemplateMode) NameBox.Text = _e.Name.Length > 0 ? _e.Name : "template";
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            // Default the name to the first host, like a quick connect.
            NameBox.Text = _hosts.FirstOrDefault(h => h.Host.Length > 0)?.Host ?? (_e.Kind == EntryKind.Web ? UrlBox.Text : "");
            if (string.IsNullOrWhiteSpace(NameBox.Text)) { NameBox.Focus(); return; }
        }
        _e.Name = NameBox.Text.Trim();
        _e.Tags = string.IsNullOrWhiteSpace(TagsBox.Text) ? null : TagsBox.Text.Trim();
        if (_e.Kind == EntryKind.Ssh && JumpPath.Text.Contains("loop")) { TabAdvanced.IsChecked = true; SecJump.IsOpen = true; JumpBox.Focus(); return; }
        if (TotpBox.Text.Trim().Length > 0 && !Totp.IsValid(TotpBox.Text)) { TabGeneral.IsChecked = true; TotpBox.Focus(); UpdateTotp(); return; }
        if (!SaveMisc()) return;
        _e.ZabbixHostId = _zabbixHostId;

        if (_e.IsConnectable)
        {
            // A template keeps a port-only first row, so its entries start on that port.
            _e.Endpoints = _hosts.Where((h, i) => !string.IsNullOrWhiteSpace(h.Host) || (TemplateMode && i == 0 && h.Port.Trim().Length > 0))
                .Select(h => new HostEndpoint(h.Host.Trim(), int.TryParse(h.Port, out var p) ? p : 0)).ToList();
        }

        if (_e.IsConnectable || _e.Kind == EntryKind.Folder)
        {
            _e.Login = SelectedLogin;
            if (_e.Login == LoginSource.Saved)
            {
                if (CredBox.SelectedItem is not CredChoice cc) { CredBox.Focus(); return; }
                _e.CredentialId = cc.Id;
            }
            else _e.CredentialId = null;
            if (_e.Login == LoginSource.Embedded)
            {
                _e.Credential ??= new();
                ReadCredential(_e.Credential);
                if (SaveAsCredential.IsChecked == true && !TemplateMode)
                {
                    // Also keep it as its own credential entry, and link to that instead.
                    NewCredential = new Entry { Kind = EntryKind.Credential, ParentId = _e.ParentId, Name = DisplayName(_e.Credential, _e.Name), Credential = _e.Credential };
                    _e.Credential = null;
                    _e.Login = LoginSource.Saved;
                    _e.CredentialId = NewCredential.Id;
                }
            }
            else _e.Credential = null;
        }

        switch (_e.Kind)
        {
            case EntryKind.Rdp:
                _e.Rdp ??= new();
                SaveDisplay(_e.Rdp); SaveResources(_e.Rdp); SaveGateway(_e.Rdp);
                _e.Rdp.IgnoreCertificateErrors = RdpIgnoreCert.IsChecked == true;
                _e.Rdp.AdminSession = RdpAdmin.IsChecked == true;
                break;
            case EntryKind.Ssh:
                _e.Ssh ??= new();
                SaveTerminal(_e.Ssh); SaveAuth(_e.Ssh); SaveScript(_e.Ssh);
                _e.Ssh.StartupCommand = string.IsNullOrWhiteSpace(SshStartup.Text) ? null : SshStartup.Text;
                _e.Ssh.DownloadFolder = string.IsNullOrWhiteSpace(SshDownloads.Text) ? null : SshDownloads.Text.Trim();
                _e.Ssh.JumpHostId = (JumpBox.SelectedItem as JumpChoice)?.Id;
                var forwards = _forwards.Select(f => f.ToForward()).OfType<PortForward>().ToList();
                _e.Ssh.Forwards = forwards.Count > 0 ? forwards : null;
                break;
            case EntryKind.Web:
                _e.Web ??= new();
                _e.Web.Url = WebSettings.NormalizeUrl(UrlBox.Text);
                SaveBrowser(_e.Web);
                _e.Web.AutoFill = WebAutoFill.IsChecked == true;
                _e.Web.AutoSubmit = WebAutoSubmit.IsChecked == true;
                _e.Web.FillTotp = WebFillTotp.IsChecked == true;
                _e.Web.UserFieldSelector = string.IsNullOrWhiteSpace(WebUserSel.Text) ? null : WebUserSel.Text.Trim();
                _e.Web.PasswordFieldSelector = string.IsNullOrWhiteSpace(WebPassSel.Text) ? null : WebPassSel.Text.Trim();
                _e.Web.SubmitSelector = string.IsNullOrWhiteSpace(WebSubmitSel.Text) ? null : WebSubmitSel.Text.Trim();
                break;
            case EntryKind.Folder:
                // Defaults for the entries inside that tick "Folder" on a section.
                _e.Rdp ??= new(); SaveDisplay(_e.Rdp); SaveResources(_e.Rdp); SaveGateway(_e.Rdp);
                _e.Ssh ??= new(); SaveTerminal(_e.Ssh); SaveAuth(_e.Ssh);
                _e.Web ??= new(); SaveBrowser(_e.Web);
                break;
            case EntryKind.Vnc:
                _e.Vnc ??= new();
                _e.Vnc.Viewer = (VncViewer)(VncViewerBox.SelectedItem ?? VncViewer.TigerVnc);
                _e.Vnc.ViewOnly = VncViewOnly.IsChecked == true;
                break;
            case EntryKind.Credential:
                _e.Credential ??= new();
                ReadCredential(_e.Credential);
                break;
            case EntryKind.Serial:
                _e.Serial ??= new();
                _e.Ssh ??= new();
                _e.Serial.PortName = string.IsNullOrWhiteSpace(SerialPortBox.Text) ? "COM1" : SerialPortBox.Text.Trim().ToUpperInvariant();
                _e.Serial.BaudRate = int.TryParse(SerialBaudBox.Text, out var baud) && baud > 0 ? baud : 9600;
                _e.Serial.DataBits = SerialDataBox.SelectedItem as int? ?? 8;
                _e.Serial.Parity = SerialParityBox.SelectedItem as string ?? "None";
                _e.Serial.StopBits = SerialStopBox.SelectedItem as string ?? "One";
                _e.Serial.FlowControl = SerialFlowBox.SelectedItem as string ?? "None";
                SaveTerminal(_e.Ssh); SaveScript(_e.Ssh);
                break;
            case EntryKind.Ftp:
                _e.Ftp ??= new();
                _e.Ftp.UseTls = FtpTls.IsChecked == true;
                _e.Ftp.IgnoreCertificateErrors = FtpIgnoreCert.IsChecked == true;
                _e.Ftp.StartFolder = string.IsNullOrWhiteSpace(FtpStart.Text) ? null : FtpStart.Text.Trim();
                break;
            case EntryKind.Proxmox:
                _e.Proxmox ??= new();
                _e.Proxmox.Node = string.IsNullOrWhiteSpace(PveNode.Text) ? "pve" : PveNode.Text.Trim();
                if (!int.TryParse(PveVmId.Text, out var vmid) || vmid <= 0) { PveVmId.Focus(); return; }
                _e.Proxmox.VmId = vmid;
                _e.Proxmox.Container = PveContainer.IsChecked == true;
                _e.Proxmox.IgnoreCertificateErrors = PveIgnoreCert.IsChecked == true;
                break;
            case EntryKind.PowerShell:
                _e.PowerShell ??= new();
                _e.PowerShell.UseSsl = PsSsl.IsChecked == true;
                _e.PowerShell.ConfigurationName = string.IsNullOrWhiteSpace(PsConfig.Text) ? null : PsConfig.Text.Trim();
                break;
            case EntryKind.Telnet:
                _e.Ssh ??= new();
                SaveTerminal(_e.Ssh); SaveScript(_e.Ssh);
                break;
            case EntryKind.Sftp:
                _e.Ssh ??= new();
                break;
        }
        Close(true);
    }

    private static string DisplayName(CredentialData c, string fallback) =>
        c.UserName is { Length: > 0 } u ? (c.Domain is { Length: > 0 } d ? $"{d}\\{u}" : u) : fallback + " login";

    /// <summary>Copies the form into <paramref name="c"/>. Secrets are only replaced when something new was entered.</summary>
    private void ReadCredential(CredentialData c)
    {
        var t = SelectedType;
        if (c.Type != t)
        {
            // Changing the type drops what belonged to the old one.
            c.ProtectedPassword = null; c.ProtectedPrivateKey = null; c.ProtectedPassphrase = null; c.ProtectedCertificate = null; c.PrivateKeyPath = null;
        }
        c.Type = t;
        c.UserName = t is CredentialType.Password or CredentialType.SshKey && UserBox.Text.Trim().Length > 0 ? UserBox.Text.Trim() : null;
        c.Domain = t == CredentialType.Password && !string.IsNullOrWhiteSpace(DomainBox.Text) ? DomainBox.Text.Trim() : null;
        c.Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text;
        c.AskPassword = t == CredentialType.Password && AskPasswordBox.IsChecked == true;
        if (c.AskPassword) c.ProtectedPassword = null;
        else if (PasswordBox.Text.Length > 0) c.ProtectedPassword = _protector.Protect(PasswordBox.Text);
        if (t == CredentialType.SshKey)
        {
            if (KeyFromDisk.IsChecked == true) { c.PrivateKeyPath = KeyPathBox.Text.Trim(); c.ProtectedPrivateKey = null; }
            else
            {
                c.PrivateKeyPath = null;
                if (KeyBox.Text.Trim().Length > 0) c.ProtectedPrivateKey = _protector.Protect(KeyBox.Text.Trim() + "\n");
            }
            if (PassphraseBox.Text.Length > 0) c.ProtectedPassphrase = _protector.Protect(PassphraseBox.Text);
        }
        if (t == CredentialType.Certificate && _certBase64 is not null) c.ProtectedCertificate = _protector.Protect(_certBase64);
        if (t is not (CredentialType.Password or CredentialType.SshKey)) c.ProtectedTotpSecret = null;
        else if (TotpBox.Text.Trim().Length > 0) c.ProtectedTotpSecret = _protector.Protect(TotpBox.Text.Trim());
        else if (_totpRemoved) c.ProtectedTotpSecret = null;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
