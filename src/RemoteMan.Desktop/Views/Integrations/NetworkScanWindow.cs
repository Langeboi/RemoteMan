using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.App.Views;
using RemoteMan.Core.Discovery;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Desktop.Platform;
using RemoteMan.Gateway;
using FolderChoice = RemoteMan.Desktop.Views.Settings.ImportWindow.FolderChoice;

namespace RemoteMan.Desktop.Views.Integrations;

/// <summary>
/// Scans saved subnets for SSH, RDP, web and other services, names what it finds and checks logins, then makes
/// entries for the ticked ones. Services that already have an entry are shown but can't be ticked.
/// </summary>
public sealed class NetworkScanWindow : Window
{
    private const string RowCols = "26,*,150,2*,150";

    // ── Rows ──────────────────────────────────────────────────────────────────────────────────────────────

    private sealed class SubnetRow(SavedSubnet s)
    {
        public SavedSubnet Saved { get; } = s;
        public string Range => Saved.Range;
        public string Title => Saved.Name is { Length: > 0 } n ? $"{n}  ·  {Saved.Range}" : Saved.Range;
        public string Detail
        {
            get
            {
                var n = ScanRange.Count(Saved.Range);
                var count = n == 1 ? "1 address" : $"{n} addresses";
                return Saved.Site is { Length: > 0 } site ? $"{count} · through gateway site {site}" : $"{count} · from this computer";
            }
        }
        public CheckBox? Box { get; set; }
    }

    private sealed class CredentialRow
    {
        public Entry? Entry { get; init; }
        public ScanLogin? Typed { get; init; }
        public Guid Id => Entry?.Id ?? Typed!.Id;
        public bool IsTyped => Typed is not null;
        public string Name => Entry?.Name ?? ScanImport.TypedLoginName(Typed!.UserName, Typed.Domain);
        public string User => Entry is null ? "typed here"
            : Entry.Credential?.Type == CredentialType.SshKey ? $"{Entry.Credential.UserName} (key)" : Entry.Credential?.UserName ?? "";
        private bool _selected;
        public bool Selected
        {
            get => _selected;
            set { _selected = value; if (Typed is not null) Typed.Selected = value; }
        }
    }

    /// <summary>One found service: ticked = an entry gets made for it.</summary>
    private sealed class ServiceChip
    {
        public ServiceChip(ServiceFinding f, Entry? existing)
        {
            Finding = f;
            Existing = existing;
            Create = ScanImport.SuggestByDefault(f, existing);
        }

        public ServiceFinding Finding { get; }
        public Entry? Existing { get; }
        public bool Create { get; set; }
        public ToggleButton? Button { get; set; }
        public bool CanCreate => Existing is null;
        public bool Unsure => !Finding.Confirmed && Existing is null;
        public string Label
        {
            get
            {
                var name = Finding.Kind switch
                {
                    EntryKind.Web => Finding.Tls ? "HTTPS" : "HTTP",
                    EntryKind.PowerShell => "WinRM",
                    EntryKind.WinBox => "WinBox",
                    EntryKind.Telnet => "Telnet",
                    _ => Finding.Kind.ToString().ToUpperInvariant(),
                };
                var dflt = Finding.Kind == EntryKind.Web ? (Finding.Tls ? 443 : 80) : Entry.DefaultPort(Finding.Kind);
                return Finding.Port == dflt ? name : $"{name} {Finding.Port}";
            }
        }
        public string Tip
        {
            get
            {
                if (Existing is { } e) return $"Already in RemoteMan as \"{e.Name}\"";
                var lines = new List<string>
                {
                    Finding.Confirmed ? $"{Label}: {Finding.Product}" : $"Port {Finding.Port} is open but didn't answer like {Label}. Tick it if you know it is.",
                };
                if (Finding.Title is { } t && t != Finding.Product) lines.Add($"Page title: {t}");
                if (Finding.RedirectsToHttps) lines.Add("Only sends you on to HTTPS, so it isn't ticked.");
                if (Finding.Kind == EntryKind.Rdp) lines.Add(Finding.Nla ? "Network Level Authentication: on" : "Network Level Authentication: off");
                if (Finding.LoginNote is { } n) lines.Add("Logins: " + n);
                return string.Join("\n", lines);
            }
        }
    }

    private sealed class DeviceRow
    {
        public DeviceRow(ScanHost host, ScanIndex index, IReadOnlyDictionary<Guid, string> credentialNames)
        {
            Host = host;
            Name = ScanImport.DefaultName(host);
            Services = host.Services.Select(f => new ServiceChip(f, index.Find(host, f))).ToList();
            var logins = host.Services.Where(s => s.CredentialId is not null).Select(s => s.CredentialId!.Value).Distinct().ToList();
            Login = logins.Count > 0 ? string.Join(", ", logins.Select(id => credentialNames.GetValueOrDefault(id, "saved login"))) : "–";
            HasLogin = logins.Count > 0;
            var notes = host.Services.Where(s => s.LoginNote is not null && !s.RedirectsToHttps).Select(s => $"{s.Tag} {s.Port}: {s.LoginNote}").ToList();
            LoginTip = notes.Count > 0 ? string.Join("\n", notes) : HasLogin ? "Checked by the device" : "No login was tried (none ticked, or nothing here takes one).";
            AlreadyThere = index.AtHost(host);
        }

        public ScanHost Host { get; }
        public List<ServiceChip> Services { get; }
        public IReadOnlyList<Entry> AlreadyThere { get; }
        public string Address => Host.Address;
        public string Where => string.Join(" · ", new[] { Host.Site is { } s ? $"via {s}" : null, Host.Mac }.Where(x => x is not null));
        public string Login { get; }
        public bool HasLogin { get; }
        public string LoginTip { get; }
        public string Name { get; set; }
        public bool CanSelect => Services.Any(s => s.CanCreate);
        public bool HasNew => CanSelect;
        public CheckBox? Box { get; set; }
        public Control? View { get; set; }

        public string Detail
        {
            get
            {
                var parts = new List<string>();
                if (Host.Os is { Length: > 0 } os) parts.Add(os);
                parts.Add(Host.BestName is { } n ? $"name from {n.SourceText}" : "no name found");
                if (AlreadyThere.Count > 0 && !CanSelect) parts.Add("all in RemoteMan");
                return string.Join(" · ", parts);
            }
        }

        public string DetailTip
        {
            get
            {
                var lines = Host.Names.OrderBy(n => n.Source).Select(n => $"{n.Name}  ({n.SourceText})").ToList();
                if (lines.Count == 0) lines.Add("DNS, NetBIOS and the certificates gave no name.");
                if (AlreadyThere.Count > 0) lines.Add("In RemoteMan: " + string.Join(", ", AlreadyThere.Select(e => $"{e.Name} ({EntryNode.KindTagFor(e.Kind)})")));
                return string.Join("\n", lines);
            }
        }
    }

    // ── State ─────────────────────────────────────────────────────────────────────────────────────────────

    private readonly MainViewModel _main;
    private readonly AppSettings _settings;
    private readonly ScannerSettings _cfg;
    private readonly ObservableCollection<SubnetRow> _subnets = new();
    private readonly ObservableCollection<CredentialRow> _creds = new();
    private readonly List<DeviceRow> _rows = new();
    private readonly Dictionary<string, CheckBox> _serviceBoxes = new();
    private Dictionary<string, string[]> _resolved = new(StringComparer.OrdinalIgnoreCase);
    private Task? _resolving;
    private CancellationTokenSource? _scan;
    private readonly Stopwatch _clock = new();
    private List<ScanCredential> _typedUsed = new();
    private bool _syncing;

    // ── Controls ──────────────────────────────────────────────────────────────────────────────────────────

    private readonly StackPanel _subnetList = new();
    private readonly TextBlock _noSubnets = Hint("No subnets saved yet. Add one below; it's kept for next time.");
    private readonly TextBox _range = new() { FontSize = 11, PlaceholderText = "10.0.10.0/24 or 10.0.10.20-60" };
    private readonly TextBox _name = new() { FontSize = 11, PlaceholderText = "Name (optional), e.g. Lab", Margin = new Thickness(0, 4, 0, 0) };
    private readonly ComboBox _site = new() { Width = 110, Margin = new Thickness(6, 4, 0, 0) };
    private readonly TextBlock _rangeError = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), IsVisible = false };
    private readonly WrapPanel _servicePanel = new();
    private readonly TextBox _extraPorts = new() { FontSize = 11 };
    private readonly StackPanel _credList = new();
    private readonly TextBlock _noCreds = Hint("No logins yet. Tick saved credentials here, or type user names and passwords below.");
    private readonly TextBox _user = new() { PlaceholderText = "User name", Margin = new Thickness(0, 0, 3, 0) };
    private readonly TextBox _pass = new() { PlaceholderText = "Password", PasswordChar = '●', Margin = new Thickness(3, 0, 0, 0) };
    private readonly TextBox _domain = new() { PlaceholderText = "Domain (optional)", Margin = new Thickness(0, 4, 3, 0) };
    private readonly CheckBox _saveLogins = new() { Content = "Save typed logins that work as credentials", Margin = new Thickness(0, 6, 0, 0), MinWidth = 0 };
    private readonly Button _scanButton = new() { Content = "Scan", Height = 30, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Classes = { "accent" } };
    private readonly CheckBox _hideExisting = new() { Content = "Hide what's already in RemoteMan", VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
    private readonly TextBlock _status = new() { Text = "Pick subnets and press Scan.", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progress = new() { Height = 2, MinHeight = 2, Margin = new Thickness(12, 0, 12, 6), Opacity = 0 };
    private readonly StackPanel _list = new();
    private readonly TextBlock _empty = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 380,
        Text = "Devices show up here as they answer. Every open port is checked by talking its protocol, so only real SSH, RDP and web servers count.",
    };
    private readonly ComboBox _folder = new() { Width = 240 };
    private readonly CheckBox _folderPerRange = new() { Content = "A folder per subnet", Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
    private readonly ComboBox _address = new() { Width = 190, ItemsSource = new[] { "IP address", "DNS name, IP as fallback" } };
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
    private readonly Button _create = new() { Content = "Create entries", MinWidth = 120, IsDefault = true, IsEnabled = false, Classes = { "accent" } };
    private readonly TextBlock _source = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };

    private static TextBlock Hint(string text) => new() { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), Foreground = Ui.B("Muted") };
    private static TextBlock SectionHead(string text) => new() { Text = text, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Ui.B("Muted"), Margin = new Thickness(0, 14, 0, 6) };

    public NetworkScanWindow(MainViewModel main, AppSettings settings, Guid? folder = null)
    {
        _main = main;
        _settings = settings;
        _cfg = settings.Scanner;
        Title = "Network scan";
        Width = 1120; Height = 720; MinWidth = 860; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        foreach (var t in new[] { _status, _empty, _summary, _source }) t.Foreground = Ui.B("Muted");
        _status.Foreground = Ui.B("Text");
        _rangeError.Foreground = Ui.B("Bad");
        _range.FontFamily = Ui.Mono;
        _extraPorts.FontFamily = Ui.Mono;
        ToolTip.SetTip(_range, "10.0.10.0/24, 10.0.10.20-60, 192.168.1.7 or a host name. Several with commas.");
        ToolTip.SetTip(_name, "Optional: a name for the subnet, also used as its folder name.");
        ToolTip.SetTip(_extraPorts, "Ports to check too, e.g. 9443, 10000. What answers (SSH, HTTPS, HTTP, RDP) decides the entry.");
        ToolTip.SetTip(_domain, "Optional: the Windows domain (CORP), for RDP logins.");
        ToolTip.SetTip(_saveLogins, "On: a typed login that works is saved once as a credential in the folder's Credentials folder and linked to the entries. Off: it's typed into each new entry.");
        ToolTip.SetTip(_folderPerRange, "Makes a folder named after each subnet (its name, or the range) inside the folder you picked.");
        AutomationProperties.SetName(_range, "Subnet or range");
        AutomationProperties.SetName(_name, "Subnet name");
        AutomationProperties.SetName(_site, "Reach through");
        AutomationProperties.SetName(_extraPorts, "Other ports");
        AutomationProperties.SetName(_folder, "Put them in");
        AutomationProperties.SetName(_address, "Connect by");

        foreach (var s in _cfg.Subnets) _subnets.Add(new SubnetRow(s));
        _subnets.CollectionChanged += (_, _) => RenderSubnets();

        var on = _cfg.Services is { } list ? list.ToHashSet() : ScanService.Catalog.Where(s => s.OnByDefault).Select(s => s.Id).ToHashSet();
        foreach (var svc in ScanService.Catalog)
        {
            var box = new CheckBox { Content = svc.Label, IsChecked = on.Contains(svc.Id), Margin = new Thickness(0, 2, 12, 2), MinWidth = 76 };
            ToolTip.SetTip(box, $"Port {svc.Port}");
            _serviceBoxes[svc.Id] = box;
            _servicePanel.Children.Add(box);
        }
        _extraPorts.Text = _cfg.ExtraPorts ?? "";

        if (main.Store is { } store)
        {
            var chosen = _cfg.Credentials;
            var usable = store.Entries
                .Where(e => e.Kind == EntryKind.Credential && e.Credential is { } c && !c.AskPassword
                            && (c.Type == CredentialType.SshKey || c.Type == CredentialType.Password && !string.IsNullOrEmpty(c.ProtectedPassword)))
                .OrderBy(e => chosen.IndexOf(e.Id) is var i and >= 0 ? i : int.MaxValue)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var e in usable) _creds.Add(new CredentialRow { Entry = e, Selected = chosen.Contains(e.Id) });
        }
        foreach (var l in _cfg.Logins) _creds.Add(new CredentialRow { Typed = l, Selected = l.Selected });
        _creds.CollectionChanged += (_, _) => RenderCreds();
        _saveLogins.IsChecked = _cfg.SaveLoginsAsCredentials;

        var folders = new List<FolderChoice> { new(null, "(top level)") };
        if (main.Store is { } st)
        {
            var all = st.Entries.Where(e => e.Kind == EntryKind.Folder).ToList();
            string PathOf(Entry f) => f.ParentId is { } p && all.FirstOrDefault(x => x.Id == p) is { } parent ? PathOf(parent) + " / " + f.Name : f.Name;
            folders.AddRange(all.Select(f => new FolderChoice(f.Id, PathOf(f))).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase));
        }
        _folder.ItemsSource = folders;
        _folder.SelectedItem = folders.FirstOrDefault(f => f.Id == (folder ?? main.ImportParentFolder())) ?? folders[0];
        _folderPerRange.IsChecked = _cfg.FolderPerRange;
        _address.SelectedIndex = (int)_cfg.Address;
        _hideExisting.IsChecked = _cfg.HideExisting;
        _source.Text = main.Store is not null ? $"into {_settings.Active.Name}" : "";

        Content = BuildLayout();
        RenderSubnets();
        RenderCreds();
        RenderRows();

        Opened += async (_, _) =>
        {
            await LoadSitesAsync();
            // Names that entries use, looked up once, so an entry made with a DNS name still counts as "already there".
            _resolving = ResolveEntryNamesAsync();
            _range.Focus();
        };
        Closing += (_, _) => { _scan?.Cancel(); SaveChoices(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        UpdateSummary();
    }

    private Control BuildLayout()
    {
        DockPanel.SetDock(_source, Dock.Right);
        var title = new Border
        {
            Height = 28, Background = Ui.B("Header"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel { Margin = new Thickness(10, 0), Children = { _source, new TextBlock { Text = "Network scan", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } } },
        };
        DockPanel.SetDock(title, Dock.Top);

        // Where entries go, and the button that makes them
        var close = new Button { Content = "Close", MinWidth = 76, IsCancel = true };
        close.Click += (_, _) => Close();
        _create.Click += async (_, _) => await CreateAsync();
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _summary, _create, close } };
        DockPanel.SetDock(right, Dock.Right);
        var put = Ui.Muted("Put them in"); put.Margin = new Thickness(0, 0, 8, 0);
        var by = Ui.Muted("Connect by"); by.Margin = new Thickness(16, 0, 8, 0);
        var where = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Children = { put, _folder, _folderPerRange, by, _address } };
        var footer = new Border
        {
            Background = Ui.B("Header"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8),
            Child = new DockPanel { Children = { right, where } },
        };
        DockPanel.SetDock(footer, Dock.Bottom);

        // Setup column
        var setup = new StackPanel { Margin = new Thickness(12, 0, 12, 12) };
        setup.Children.Add(SectionHead("SUBNETS"));
        setup.Children.Add(_subnetList);
        setup.Children.Add(_noSubnets);
        var add = new Button { Content = "Add", Margin = new Thickness(6, 0, 0, 0), MinWidth = 48 };
        add.Click += (_, _) => AddTypedSubnet();
        _range.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; AddTypedSubnet(); } };
        _range.TextChanged += (_, _) => _rangeError.IsVisible = false;
        var rangeGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        void Put(Control c, int row, int col, int span = 1) { Grid.SetRow(c, row); Grid.SetColumn(c, col); Grid.SetColumnSpan(c, span); rangeGrid.Children.Add(c); }
        Put(_range, 0, 0); Put(add, 0, 1); Put(_name, 1, 0); Put(_site, 1, 1); Put(_rangeError, 2, 0, 2);
        setup.Children.Add(rangeGrid);
        setup.Children.Add(SectionHead("LOOK FOR"));
        setup.Children.Add(_servicePanel);
        var other = Ui.Muted("Other ports"); other.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(other, Dock.Left);
        setup.Children.Add(new DockPanel { Margin = new Thickness(0, 6, 0, 0), Children = { other, _extraPorts } });
        setup.Children.Add(SectionHead("LOGINS TO TRY"));
        setup.Children.Add(_credList);
        setup.Children.Add(_noCreds);
        var addLogin = new Button { Content = "Add login", Margin = new Thickness(3, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        addLogin.Click += (_, _) => AddLogin();
        foreach (var t in new[] { _user, _pass, _domain }) t.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; AddLogin(); } };
        var loginGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(0, 6, 0, 0) };
        Grid.SetColumn(_pass, 1); Grid.SetRow(_domain, 1); Grid.SetRow(addLogin, 1); Grid.SetColumn(addLogin, 1);
        loginGrid.Children.Add(_user); loginGrid.Children.Add(_pass); loginGrid.Children.Add(_domain); loginGrid.Children.Add(addLogin);
        setup.Children.Add(loginGrid);
        setup.Children.Add(_saveLogins);
        setup.Children.Add(new TextBlock
        {
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Foreground = Ui.B("Muted"),
            Text = "Tried in this order on SSH, RDP with NLA and web pages with a login pop-up: if one is refused, the next is tried. The device itself checks them, and the ones that work are linked to the new entries.",
        });
        _scanButton.Click += async (_, _) => await ScanAsync();
        var scanBar = new Border { BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 10), Child = _scanButton };
        DockPanel.SetDock(scanBar, Dock.Bottom);
        var setupPane = new Border
        {
            Background = Ui.B("Panel2"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new DockPanel { Children = { scanBar, new ScrollViewer { Content = setup } } },
        };

        // Results
        var all = new Button { Content = "Select all", Margin = new Thickness(12, 0, 0, 0) };
        var none = new Button { Content = "Select none", Margin = new Thickness(6, 0, 0, 0) };
        all.Click += (_, _) => SelectAll(true);
        none.Click += (_, _) => SelectAll(false);
        _hideExisting.IsCheckedChanged += (_, _) => RenderRows();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Children = { _hideExisting, all, none } };
        DockPanel.SetDock(tools, Dock.Right);
        var top = new DockPanel { Margin = new Thickness(12, 10, 12, 6), Children = { tools, _status } };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(_progress, Dock.Top);
        var head = Ui.Cols(RowCols, (1, Ui.Head("DEVICE")), (2, Ui.Head("ADDRESS")), (3, Ui.Head("CREATE ENTRIES FOR")), (4, Ui.Head("LOGIN")));
        head.Margin = new Thickness(21, 0, 22, 4);
        DockPanel.SetDock(head, Dock.Top);
        AutomationProperties.SetName(_list, "Devices found");
        var listBox = new Border
        {
            Margin = new Thickness(12, 0, 12, 12), Background = Ui.B("Panel2"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Child = new Panel { Children = { new ScrollViewer { Content = _list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, _empty } },
        };
        var results = new DockPanel { Background = Ui.B("Panel"), Children = { top, _progress, head, listBox } };

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*") };
        Grid.SetColumn(results, 1);
        body.Children.Add(setupPane);
        body.Children.Add(results);
        return new DockPanel { Children = { title, footer, body } };
    }

    private void RenderSubnets()
    {
        _subnetList.Children.Clear();
        foreach (var s in _subnets)
        {
            var box = new CheckBox { IsChecked = s.Saved.Selected, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 6, 0), MinWidth = 0 };
            AutomationProperties.SetName(box, s.Title);
            box.IsCheckedChanged += (_, _) => s.Saved.Selected = box.IsChecked == true;
            s.Box = box;
            var remove = new Button { Content = "✕", Classes = { "flat" }, Padding = new Thickness(4, 0), FontSize = 10 };
            ToolTip.SetTip(remove, "Remove this subnet");
            AutomationProperties.SetName(remove, "Remove subnet");
            remove.Click += (_, _) => { _subnets.Remove(s); _cfg.Subnets.Remove(s.Saved); SaveChoices(); };
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(box, Dock.Left);
            var title = new TextBlock { Text = s.Title, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(title, s.Range);
            _subnetList.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(3), Background = Ui.B("Bg"), BorderBrush = Ui.B("BorderSoft"), BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 4), Margin = new Thickness(0, 0, 0, 4),
                Child = new DockPanel { Children = { remove, box, new StackPanel { Children = { title, new TextBlock { Text = s.Detail, FontSize = 10, Foreground = Ui.B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis } } } } },
            });
        }
        _noSubnets.IsVisible = _subnets.Count == 0;
    }

    private void RenderCreds()
    {
        _credList.Children.Clear();
        foreach (var c in _creds)
        {
            var box = new CheckBox
            {
                IsChecked = c.Selected, Margin = new Thickness(0, 1), MinWidth = 0,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = c.Name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150 },
                        new TextBlock { Text = c.User, FontSize = 11, Foreground = Ui.B("Muted"), Margin = new Thickness(6, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 100, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            AutomationProperties.SetName(box, c.Name);
            box.IsCheckedChanged += (_, _) => c.Selected = box.IsChecked == true;
            var row = new DockPanel();
            if (c.Typed is { } t)
            {
                var remove = new Button { Content = "✕", Classes = { "flat" }, Padding = new Thickness(4, 0), FontSize = 10 };
                ToolTip.SetTip(remove, "Remove this login");
                AutomationProperties.SetName(remove, "Remove login");
                remove.Click += (_, _) => { _creds.Remove(c); _cfg.Logins.Remove(t); SaveChoices(); };
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
            }
            row.Children.Add(box);
            _credList.Children.Add(row);
        }
        _noCreds.IsVisible = _creds.Count == 0;
    }

    private async Task LoadSitesAsync()
    {
        var items = new List<string> { "Direct" };
        var gw = GatewayService.Instance;
        try
        {
            if (gw.IsConfigured)
                items.AddRange((await gw.SitesAsync()).Select(s => s.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception) { /* the gateway is down: scans run from here */ }
        _site.ItemsSource = items;
        _site.SelectedIndex = 0;
        _site.IsEnabled = items.Count > 1;
        ToolTip.SetTip(_site, items.Count > 1 ? "Scan from this computer (Direct), or from a gateway site's connector." : "Scans run from this computer. With the gateway set up, a site's connector can scan its own network.");
    }

    private async Task ResolveEntryNamesAsync()
    {
        if (_main.Store is not { } store) return;
        var names = ScanIndex.NamesToResolve(store.Entries).Take(2000).ToList();
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            await Parallel.ForEachAsync(names, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = cts.Token }, async (n, ct) =>
            {
                try
                {
                    var ips = await System.Net.Dns.GetHostAddressesAsync(n, ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
                    found[n] = ips.Select(i => i.ToString()).ToArray();
                }
                catch (Exception) { }
            });
        }
        catch (OperationCanceledException) { }
        _resolved = new Dictionary<string, string[]>(found, StringComparer.OrdinalIgnoreCase);
    }

    // ── Subnets and logins ────────────────────────────────────────────────────────────────────────────────

    private bool AddTypedSubnet()
    {
        var text = (_range.Text ?? "").Trim();
        if (text.Length == 0) return false;
        var parsed = ScanRange.Parse(text);
        if (!parsed.Ok)
        {
            _rangeError.Text = parsed.Errors.FirstOrDefault() ?? "Nothing to scan in that.";
            _rangeError.IsVisible = true;
            return false;
        }
        var site = _site.SelectedIndex > 0 ? _site.SelectedItem as string : null;
        var existing = _subnets.FirstOrDefault(s => string.Equals(s.Range, text, StringComparison.OrdinalIgnoreCase) && s.Saved.Site == site);
        if (existing is not null)
        {
            existing.Saved.Selected = true;
            if (existing.Box is { } b) b.IsChecked = true;
        }
        else
        {
            var saved = new SavedSubnet { Range = text, Name = (_name.Text ?? "").Trim() is { Length: > 0 } n ? n : null, Site = site, Selected = true };
            _cfg.Subnets.Add(saved);
            _subnets.Add(new SubnetRow(saved));
        }
        _range.Text = "";
        _name.Text = "";
        SaveChoices();
        return true;
    }

    private void AddLogin()
    {
        var user = (_user.Text ?? "").Trim();
        var pass = _pass.Text ?? "";
        if (user.Length == 0 || pass.Length == 0) { _user.Focus(); return; }
        var domain = (_domain.Text ?? "").Trim() is { Length: > 0 } d ? d : null;
        var login = new ScanLogin { UserName = user, Domain = domain, ProtectedPassword = new LocalSecretProtector().Protect(pass), Selected = true };
        _cfg.Logins.Add(login);
        _creds.Add(new CredentialRow { Typed = login, Selected = true });
        _user.Text = "";
        _pass.Text = "";
        _domain.Text = "";
        _user.Focus();
        SaveChoices();
    }

    private void SaveChoices()
    {
        _cfg.Services = _serviceBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        _cfg.ExtraPorts = (_extraPorts.Text ?? "").Trim() is { Length: > 0 } p ? p : null;
        // Ticked logins first, in their order, so the list keeps the order they're tried in.
        _cfg.Credentials = _creds.Where(c => c.Selected && c.Entry is not null).Select(c => c.Id).ToList();
        _cfg.SaveLoginsAsCredentials = _saveLogins.IsChecked == true;
        _cfg.FolderPerRange = _folderPerRange.IsChecked == true;
        _cfg.Address = (ScanAddressChoice)Math.Max(0, _address.SelectedIndex);
        _cfg.HideExisting = _hideExisting.IsChecked == true;
        try { _settings.Save(); } catch (Exception) { /* kept in memory; saved with the next settings change */ }
    }

    // ── Scan ──────────────────────────────────────────────────────────────────────────────────────────────

    private async Task ScanAsync()
    {
        if (_scan is not null) { _scan.Cancel(); _scanButton.IsEnabled = false; _scanButton.Content = "Stopping…"; return; }
        if (_main.Store is not { } store || _main.Protector is not { } protector) return;

        // A range typed but not added yet is what you meant to scan.
        if ((_range.Text ?? "").Trim().Length > 0 && !AddTypedSubnet()) return;
        var targets = _subnets.Where(s => s.Saved.Selected).Select(s => new ScanTarget(s.Range, s.Saved.Site, s.Saved.Name is { Length: > 0 } n ? n : null)).ToList();
        if (targets.Count == 0) { _status.Text = "Add a subnet or tick one to scan."; return; }

        var services = ScanService.Catalog.Where(s => _serviceBoxes[s.Id].IsChecked == true).ToList();
        foreach (var port in ScanService.ParsePorts(_extraPorts.Text ?? ""))
            if (services.All(s => s.Port != port)) services.Add(ScanService.Catalog.FirstOrDefault(c => c.Port == port) ?? ScanService.Custom(port));
        if (services.Count == 0) { _status.Text = "Tick at least one service to look for."; return; }

        var creds = new List<ScanCredential>();
        var skipped = new List<string>();
        var local = new LocalSecretProtector();
        foreach (var row in _creds.Where(c => c.Selected))
        {
            try
            {
                if (row.Typed is { } t)
                {
                    var pw = t.ProtectedPassword is { Length: > 0 } pp ? local.Unprotect(pp) : null;
                    creds.Add(new ScanCredential(row.Id, row.Name, t.UserName, t.Domain, pw, null, null));
                    continue;
                }
                var r = Secrets.Resolve(row.Entry!, store, protector);
                creds.Add(new ScanCredential(row.Id, row.Name, r.UserName, r.Domain, r.Password, r.PrivateKey, r.Passphrase));
            }
            catch (Exception) { skipped.Add(row.Name); }
        }
        _typedUsed = creds.Where(c => _creds.Any(r => r.IsTyped && r.Id == c.Id)).ToList();
        SaveChoices();

        _rows.Clear();
        RenderRows();
        UpdateSummary();
        if (_resolving is not null) await _resolving;
        var index = new ScanIndex(store.Entries, _resolved);
        var credNames = _creds.ToDictionary(c => c.Id, c => c.Name);

        var gw = GatewayService.Instance;
        if (targets.Any(t => t.Site is not null) && !gw.IsConfigured)
        {
            _status.Text = "Some subnets go through the gateway, which isn't set up on this computer (☰ > Integrations > Gateway settings).";
            return;
        }
        var scanner = new NetworkScanner
        {
            DialerFor = site => site is null
                ? NetworkScanner.DirectDialer(TimeSpan.FromMilliseconds(900))
                : (host, port, ct) => GatewayTunnelStream.OpenAsync(gw.Client, site, host, port, ct),
            Ssh = new RemoteMan.Protocols.Ssh.SshLoginChecker(),
            MacLookup = ArpTable.Lookup,
        };
        var job = new ScanJob { Targets = targets, Services = services, Credentials = creds };
        var total = targets.Sum(t => ScanRange.Parse(t.Range).Hosts.Count);

        _scan = new CancellationTokenSource();
        _scanButton.Content = "Stop";
        _progress.Opacity = 1;
        _progress.Value = 0;
        _progress.Maximum = Math.Max(1, total);
        _clock.Restart();
        var what = targets.Count == 1 ? targets[0].Label ?? targets[0].Range : $"{targets.Count} subnets";
        _status.Text = $"Scanning {what}…";
        var progress = new Progress<ScanProgress>(p =>
        {
            _progress.Value = p.Done;
            _status.Text = $"Scanning {what} · {p.Done} of {p.Total} addresses · {p.Found} device{(p.Found == 1 ? "" : "s")} found";
        });
        var stopped = false;
        var token = _scan.Token;
        try
        {
            await Task.Run(() => scanner.RunAsync(job, host => Dispatcher.UIThread.Post(() => AddRow(host, index, credNames)), progress, token));
        }
        catch (OperationCanceledException) { stopped = true; }
        catch (Exception ex) { _status.Text = $"Scan stopped: {ex.GetBaseException().Message}"; stopped = true; }
        finally
        {
            _scan.Dispose();
            _scan = null;
            _scanButton.IsEnabled = true;
            _scanButton.Content = "Scan";
            _progress.Opacity = 0;
        }
        // Rows queued by the last hosts land before the summary.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var devices = _rows.Count;
        var fresh = _rows.Sum(r => r.Services.Count(s => s.CanCreate));
        var secs = _clock.Elapsed.TotalSeconds;
        _status.Text = (stopped ? "Stopped. " : "") +
            $"{devices} device{(devices == 1 ? "" : "s")} on {total} address{(total == 1 ? "" : "es")} in {secs:0} s" +
            (devices > 0 ? $" · {fresh} service{(fresh == 1 ? " is" : "s are")} not in RemoteMan yet" : "") +
            (skipped.Count > 0 ? $" · couldn't read login {string.Join(", ", skipped)} (another vault passphrase?)" : "");
        UpdateSummary();
    }

    private void AddRow(ScanHost host, ScanIndex index, IReadOnlyDictionary<Guid, string> credNames)
    {
        var row = new DeviceRow(host, index, credNames);
        var at = 0;
        while (at < _rows.Count && ScanRange.CompareHosts(_rows[at].Address, host.Address) < 0) at++;
        _rows.Insert(at, row);
        RenderRows();
        UpdateSummary();
    }

    // ── Results ───────────────────────────────────────────────────────────────────────────────────────────

    private void RenderRows()
    {
        _list.Children.Clear();
        foreach (var r in _rows.Where(r => _hideExisting.IsChecked != true || r.HasNew)) _list.Children.Add(r.View ??= RowView(r));
        _empty.IsVisible = _rows.Count == 0;
    }

    private Control RowView(DeviceRow r)
    {
        var box = new CheckBox { IsChecked = r.Services.Any(s => s.Create), IsEnabled = r.CanSelect, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        AutomationProperties.SetName(box, r.Name);
        r.Box = box;
        box.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            var on = box.IsChecked == true;
            _syncing = true;
            var anySuggested = r.Services.Any(x => x.CanCreate && ScanImport.SuggestByDefault(x.Finding, x.Existing));
            foreach (var s in r.Services.Where(s => s.CanCreate))
            {
                s.Create = on && (ScanImport.SuggestByDefault(s.Finding, s.Existing) || !anySuggested);
                if (s.Button is { } b) b.IsChecked = s.Create;
            }
            _syncing = false;
            UpdateSummary();
        };

        // Name (editable), what was found
        var name = new TextBox { Text = r.Name, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0), MinHeight = 18, FontWeight = FontWeight.SemiBold };
        ToolTip.SetTip(name, "Entry name: click to change it");
        AutomationProperties.SetName(name, "Entry name");
        name.TextChanged += (_, _) => r.Name = name.Text ?? "";
        var detail = new TextBlock { Text = r.Detail, FontSize = 11, Foreground = Ui.B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(detail, r.DetailTip);
        var device = new DockPanel { Margin = new Thickness(0, 0, 10, 0) };
        var iconTag = r.Services.FirstOrDefault()?.Finding.Tag ?? "SSH";
        if (r.Host.Vendor is { } v && IconCatalog.FindMark(v) is not null)
        {
            var img = new Image { Source = AvaloniaIcons.Render(v, null, iconTag), Width = 16, Height = 16, Margin = new Thickness(0, 2, 6, 0), VerticalAlignment = VerticalAlignment.Top };
            if (r.Host.Os is { } os) ToolTip.SetTip(img, os);
            DockPanel.SetDock(img, Dock.Left);
            device.Children.Add(img);
        }
        device.Children.Add(new StackPanel { Children = { name, detail } });

        var where = new TextBlock { Text = r.Where, FontSize = 10, Foreground = Ui.B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(where, r.Where);
        var address = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = r.Address, FontFamily = Ui.Mono, FontSize = 11 }, where } };

        var chips = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var s in r.Services) chips.Children.Add(Chip(r, s));

        var login = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (r.HasLogin) login.Children.Add(new TextBlock { Text = "✓", Foreground = Ui.B("Ok"), Margin = new Thickness(0, 0, 4, 0) });
        login.Children.Add(new TextBlock { Text = r.Login, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130, Foreground = Ui.B("Muted") });
        ToolTip.SetTip(login, r.LoginTip);

        var g = Ui.Cols(RowCols, (0, box), (1, device), (2, address), (3, chips), (4, login));
        g.ColumnDefinitions[1].MinWidth = 180;
        var border = new Border { Background = Brushes.Transparent, BorderBrush = Ui.B("BorderSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 5), Child = g };
        border.PointerEntered += (_, _) => border.Background = Ui.B("Hover");
        border.PointerExited += (_, _) => border.Background = Brushes.Transparent;
        return border;
    }

    private Control Chip(DeviceRow r, ServiceChip s)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        label.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = AvaloniaIcons.KindGeometry(s.Finding.Tag), Width = 14, Height = 14, Stretch = Stretch.Uniform, StrokeThickness = 1.2,
            Stroke = Ui.B("Muted"), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
        });
        label.Children.Add(new TextBlock { Text = s.Label, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        if (s.Unsure) label.Children.Add(new TextBlock { Text = " ?", FontSize = 11, Foreground = Ui.B("Warn"), VerticalAlignment = VerticalAlignment.Center });
        var b = new ToggleButton
        {
            Content = label, IsChecked = s.Create, IsEnabled = s.CanCreate, Margin = new Thickness(0, 1, 4, 1), Padding = new Thickness(5, 1, 6, 1),
            MinHeight = 20, Height = 22, Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(b, s.Tip);
        ToolTip.SetShowOnDisabled(b, true);
        AutomationProperties.SetName(b, s.Label);
        s.Button = b;
        b.IsCheckedChanged += (_, _) =>
        {
            s.Create = b.IsChecked == true;
            if (!_syncing && r.Box is { } box)
            {
                _syncing = true;
                box.IsChecked = r.Services.Any(x => x.Create);
                _syncing = false;
            }
            UpdateSummary();
        };
        return b;
    }

    private void SelectAll(bool on)
    {
        foreach (var r in _rows.Where(r => !on || r.CanSelect))
            if (r.Box is { } b) b.IsChecked = on;
    }

    private void UpdateSummary()
    {
        var chosen = _rows.Where(r => r.Services.Any(s => s.Create)).ToList();
        var n = chosen.Sum(r => r.Services.Count(s => s.Create));
        _summary.Text = n == 0 ? "" : $"{chosen.Count} device{(chosen.Count == 1 ? "" : "s")}";
        _create.Content = n == 1 ? "Create 1 entry" : n > 0 ? $"Create {n} entries" : "Create entries";
        _create.IsEnabled = n > 0 && _scan is null;
    }

    private async Task CreateAsync()
    {
        if (_main.Store is not { } store) return;
        if (!store.IsOnline) { _status.Text = "Offline: entries can be made when the database is back."; return; }
        SaveChoices();
        _create.IsEnabled = false;

        // Checked again against the tree as it is now: someone may have added one of these meanwhile.
        var index = new ScanIndex(store.Entries, _resolved);
        var seen = new HashSet<(string, EntryKind, int)>();
        var choices = new List<ScanChoice>();
        foreach (var r in _rows)
        {
            var services = r.Services.Where(s => s.Create && index.Find(r.Host, s.Finding) is null && seen.Add((r.Address, s.Finding.Kind, s.Finding.Port)))
                .Select(s => s.Finding).ToList();
            if (services.Count == 0) continue;
            var name = string.IsNullOrWhiteSpace(r.Name) ? r.Address : r.Name.Trim();
            choices.Add(new ScanChoice(r.Host, name, services));
        }
        var options = new ScanEntryOptions
        {
            FolderId = (_folder.SelectedItem as FolderChoice)?.Id,
            FolderPerRange = _folderPerRange.IsChecked == true,
            Address = (ScanAddressChoice)Math.Max(0, _address.SelectedIndex),
            User = store.User,
        };
        var plan = ScanImport.Plan(choices, store.Entries, options, id => id is { } g && store.Get(g) is { } f ? store.GatewayFor(f) : null);
        if (_main.Protector is { } protector)
            plan = ScanImport.WithTypedLogins(plan, _typedUsed, _saveLogins.IsChecked == true, options.FolderId, store.Entries, protector, store.User);
        // Only icons this version can draw.
        foreach (var entry in plan.NewEntries.Where(x => x.Icon is not null && IconCatalog.FindMark(x.Icon) is null)) entry.Icon = null;
        try
        {
            var all = plan.NewFolders.Concat(plan.NewEntries).ToList();
            await _main.SaveImportedAsync(all, new Progress<int>(n => _summary.Text = $"Saving {n} of {all.Count}…"));
            var made = plan.NewEntries.Count;
            _main.Message = $"Network scan: made {made} entr{(made == 1 ? "y" : "ies")} for {choices.Count} device{(choices.Count == 1 ? "" : "s")}";
            Tag = true;
            Close(true);
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't save: {ex.Message}";
            _create.IsEnabled = true;
        }
    }
}
