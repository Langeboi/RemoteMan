using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Discovery;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Gateway;

namespace RemoteMan.App.Views;

public sealed partial class ScanSubnetRow : ObservableObject
{
    public ScanSubnetRow(SavedSubnet s) { Saved = s; _selected = s.Selected; }
    public SavedSubnet Saved { get; }
    public string Range => Saved.Range;
    public string Title => Saved.Name is { Length: > 0 } n ? $"{n}  ·  {Saved.Range}" : Saved.Range;
    public string Detail
    {
        get
        {
            var n = ScanRange.Count(Saved.Range);
            var count = n == 1 ? "1 address" : $"{n} addresses";
            return Saved.Site is { Length: > 0 } site ? $"{count} · through gateway site {site}" : $"{count} · from this PC";
        }
    }
    [ObservableProperty] private bool _selected;
    partial void OnSelectedChanged(bool value) => Saved.Selected = value;
}

public sealed partial class ScanCredentialRow : ObservableObject
{
    /// <summary>A saved credential entry, or null for a login typed into the scan window.</summary>
    public Entry? Entry { get; init; }
    public ScanLogin? Typed { get; init; }
    public Guid Id => Entry?.Id ?? Typed!.Id;
    public bool IsTyped => Typed is not null;
    public string Name => Entry?.Name ?? ScanImport.TypedLoginName(Typed!.UserName, Typed.Domain);
    public string User => Entry is null ? "typed here"
        : Entry.Credential?.Type == CredentialType.SshKey ? $"{Entry.Credential.UserName} (key)" : Entry.Credential?.UserName ?? "";
    [ObservableProperty] private bool _selected;
    partial void OnSelectedChanged(bool value) { if (Typed is not null) Typed.Selected = value; }
}

/// <summary>One found service: ticked = an entry gets made for it.</summary>
public sealed partial class ScanServiceChip : ObservableObject
{
    private readonly Action _changed;
    public ScanServiceChip(ServiceFinding f, Entry? existing, Action changed)
    {
        Finding = f;
        Existing = existing;
        _changed = changed;
        _create = ScanImport.SuggestByDefault(f, existing);
    }

    public ServiceFinding Finding { get; }
    public Entry? Existing { get; }
    public bool CanCreate => Existing is null;
    public bool Unsure => !Finding.Confirmed && Existing is null;
    public string Tag => Finding.Tag;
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
            var lines = new List<string>();
            lines.Add(Finding.Confirmed ? $"{Label}: {Finding.Product}" : $"Port {Finding.Port} is open but didn't answer like {Label}. Tick it if you know it is.");
            if (Finding.Title is { } t && t != Finding.Product) lines.Add($"Page title: {t}");
            if (Finding.RedirectsToHttps) lines.Add("Only sends you on to HTTPS, so it isn't ticked.");
            if (Finding.Kind == EntryKind.Rdp) lines.Add(Finding.Nla ? "Network Level Authentication: on" : "Network Level Authentication: off");
            if (Finding.LoginNote is { } n) lines.Add("Logins: " + n);
            return string.Join("\n", lines);
        }
    }

    [ObservableProperty] private bool _create;
    partial void OnCreateChanged(bool value) => _changed();
}

public sealed partial class ScanDeviceRow : ObservableObject
{
    private bool _syncing;

    public ScanDeviceRow(ScanHost host, ScanIndex index, IReadOnlyDictionary<Guid, string> credentialNames)
    {
        Host = host;
        _name = ScanImport.DefaultName(host);
        Services = new(host.Services.Select(f => new ScanServiceChip(f, index.Find(host, f), OnChipChanged)));
        _selected = Services.Any(s => s.Create);
        var logins = host.Services.Where(s => s.CredentialId is not null).Select(s => s.CredentialId!.Value).Distinct().ToList();
        Login = logins.Count > 0 ? string.Join(", ", logins.Select(id => credentialNames.GetValueOrDefault(id, "saved login"))) : "–";
        HasLogin = logins.Count > 0;
        var notes = host.Services.Where(s => s.LoginNote is not null && !s.RedirectsToHttps).Select(s => $"{s.Tag} {s.Port}: {s.LoginNote}").ToList();
        LoginTip = notes.Count > 0 ? string.Join("\n", notes) : HasLogin ? "Checked by the device" : "No login was tried (none ticked, or nothing here takes one).";
        AlreadyThere = index.AtHost(host);
    }

    public ScanHost Host { get; }
    public ObservableCollection<ScanServiceChip> Services { get; }
    public IReadOnlyList<Entry> AlreadyThere { get; }
    public string Address => Host.Address;
    public string Where => string.Join(" · ", new[] { Host.Site is { } s ? $"via {s}" : null, Host.Mac }.Where(x => x is not null));
    public string? Os => Host.Os;
    public ImageSource? Icon =>
        Host.Vendor is { } v && VendorMarks.Find(v) is not null ? EntryIcons.Render(v, null, Services.FirstOrDefault()?.Tag ?? "SSH") : null;
    public string Login { get; }
    public bool HasLogin { get; }
    public string LoginTip { get; }
    public bool CanSelect => Services.Any(s => s.CanCreate);
    public bool HasNew => Services.Any(s => s.CanCreate);

    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (Host.Os is { Length: > 0 } os) parts.Add(os);
            if (Host.BestName is { } n) parts.Add($"name from {n.SourceText}");
            else parts.Add("no name found");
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

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _selected;

    partial void OnSelectedChanged(bool value)
    {
        if (_syncing) return;
        _syncing = true;
        foreach (var s in Services.Where(s => s.CanCreate))
            s.Create = value && (ScanImport.SuggestByDefault(s.Finding, s.Existing) || !Services.Any(x => x.CanCreate && ScanImport.SuggestByDefault(x.Finding, x.Existing)));
        _syncing = false;
        Changed?.Invoke();
    }

    private void OnChipChanged()
    {
        if (!_syncing)
        {
            _syncing = true;
            Selected = Services.Any(s => s.Create);
            _syncing = false;
        }
        Changed?.Invoke();
    }

    public event Action? Changed;
}

/// <summary>
/// Scans saved subnets for SSH, RDP, web and other services, names what it finds and checks logins, then makes
/// entries for the ticked ones. Services that already have an entry are shown but can't be ticked.
/// </summary>
public partial class NetworkScanWindow : Window
{
    private readonly MainViewModel _main;
    private readonly AppSettings _settings;
    private readonly ScannerSettings _cfg;
    private readonly ObservableCollection<ScanSubnetRow> _subnets = new();
    private readonly ObservableCollection<ScanCredentialRow> _creds = new();
    private readonly ObservableCollection<ScanDeviceRow> _rows = new();
    private readonly Dictionary<string, CheckBox> _serviceBoxes = new();
    private Dictionary<string, string[]> _resolved = new(StringComparer.OrdinalIgnoreCase);
    private Task? _resolving;
    private CancellationTokenSource? _scan;
    private readonly Stopwatch _clock = new();
    /// <summary>Typed logins of the last scan, decrypted, for saving the ones that worked.</summary>
    private List<ScanCredential> _typedUsed = new();

    public NetworkScanWindow(MainViewModel main, AppSettings settings, Guid? folder = null)
    {
        InitializeComponent();
        _main = main;
        _settings = settings;
        _cfg = settings.Scanner;

        foreach (var s in _cfg.Subnets) _subnets.Add(new ScanSubnetRow(s));
        SubnetList.ItemsSource = _subnets;
        _subnets.CollectionChanged += (_, _) => NoSubnets.Visibility = _subnets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoSubnets.Visibility = _subnets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var on = _cfg.Services is { } list ? list.ToHashSet() : ScanService.Catalog.Where(s => s.OnByDefault).Select(s => s.Id).ToHashSet();
        foreach (var svc in ScanService.Catalog)
        {
            var box = new CheckBox { Content = svc.Label, IsChecked = on.Contains(svc.Id), Margin = new Thickness(0, 2, 12, 2), MinWidth = 76,
                ToolTip = $"Port {svc.Port}" };
            _serviceBoxes[svc.Id] = box;
            ServicePanel.Children.Add(box);
        }
        ExtraPorts.Text = _cfg.ExtraPorts ?? "";

        if (main.Store is { } store)
        {
            var chosen = _cfg.Credentials;
            var usable = store.Entries
                .Where(e => e.Kind == EntryKind.Credential && e.Credential is { } c && !c.AskPassword
                            && (c.Type == CredentialType.SshKey || c.Type == CredentialType.Password && !string.IsNullOrEmpty(c.ProtectedPassword)))
                .OrderBy(e => chosen.IndexOf(e.Id) is var i and >= 0 ? i : int.MaxValue)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var e in usable) _creds.Add(new ScanCredentialRow { Entry = e, Selected = chosen.Contains(e.Id) });
        }
        foreach (var l in _cfg.Logins) _creds.Add(new ScanCredentialRow { Typed = l, Selected = l.Selected });
        CredentialList.ItemsSource = _creds;
        NoCredentials.Visibility = _creds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _creds.CollectionChanged += (_, _) => NoCredentials.Visibility = _creds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveLogins.IsChecked = _cfg.SaveLoginsAsCredentials;

        var folders = new List<ImportWindow.FolderChoice> { new(null, "(top level)") };
        if (main.Store is { } st)
        {
            var all = st.Entries.Where(e => e.Kind == EntryKind.Folder).ToList();
            string PathOf(Entry f) => f.ParentId is { } p && all.FirstOrDefault(x => x.Id == p) is { } parent ? PathOf(parent) + " / " + f.Name : f.Name;
            folders.AddRange(all.Select(f => new ImportWindow.FolderChoice(f.Id, PathOf(f))).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase));
        }
        FolderBox.ItemsSource = folders;
        FolderBox.SelectedItem = folders.FirstOrDefault(f => f.Id == (folder ?? main.ImportParentFolder())) ?? folders[0];
        FolderPerRange.IsChecked = _cfg.FolderPerRange;
        AddressBox.SelectedIndex = (int)_cfg.Address;
        HideExisting.IsChecked = _cfg.HideExisting;

        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(_rows);
        view.Filter = o => HideExisting.IsChecked != true || o is ScanDeviceRow r && r.HasNew;
        Rows.ItemsSource = view;
        _rows.CollectionChanged += (_, _) => EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        SourceText.Text = main.Store is { } s2 ? $"into {_settings.Active.Name}" : "";
        Loaded += async (_, _) =>
        {
            await LoadSitesAsync();
            // Names that entries use, looked up once, so an entry made with a DNS name still counts as "already there".
            _resolving = ResolveEntryNamesAsync();
            RangeBox.Focus();
        };
        Closing += (_, _) => { _scan?.Cancel(); SaveChoices(); };
        UpdateSummary();
    }

    private async Task LoadSitesAsync()
    {
        var items = new List<string> { "Direct" };
        var gw = GatewayService.Instance;
        if (gw.IsConfigured)
            items.AddRange((await gw.SitesAsync()).Select(s => s.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        SiteBox.ItemsSource = items;
        SiteBox.SelectedIndex = 0;
        SiteBox.IsEnabled = items.Count > 1;
        SiteBox.ToolTip = items.Count > 1 ? "Scan from this PC (Direct), or from a gateway site's connector." : "Scans run from this PC. With the gateway set up, a site's connector can scan its own network.";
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

    // ── Subnets ───────────────────────────────────────────────────────────────────────────────────────────

    private void OnRangeTyped(object sender, TextChangedEventArgs e)
    {
        RangeHint.Visibility = RangeBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        RangeError.Visibility = Visibility.Collapsed;
    }

    private void OnRangeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnAddSubnet(sender, e);
    }

    private bool AddTypedSubnet()
    {
        var text = RangeBox.Text.Trim();
        if (text.Length == 0) return false;
        var parsed = ScanRange.Parse(text);
        if (!parsed.Ok)
        {
            RangeError.Text = parsed.Errors.FirstOrDefault() ?? "Nothing to scan in that.";
            RangeError.Visibility = Visibility.Visible;
            return false;
        }
        var site = SiteBox.SelectedIndex > 0 ? SiteBox.SelectedItem as string : null;
        var existing = _subnets.FirstOrDefault(s => string.Equals(s.Range, text, StringComparison.OrdinalIgnoreCase) && s.Saved.Site == site);
        if (existing is not null) existing.Selected = true;
        else
        {
            var saved = new SavedSubnet { Range = text, Name = NameBox.Text.Trim() is { Length: > 0 } n ? n : null, Site = site };
            _cfg.Subnets.Add(saved);
            _subnets.Add(new ScanSubnetRow(saved));
        }
        RangeBox.Text = "";
        NameBox.Text = "";
        SaveChoices();
        return true;
    }

    private void OnAddSubnet(object sender, RoutedEventArgs e) => AddTypedSubnet();

    private void OnRemoveSubnet(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ScanSubnetRow row) return;
        _subnets.Remove(row);
        _cfg.Subnets.Remove(row.Saved);
        SaveChoices();
    }

    private void SaveChoices()
    {
        _cfg.Services = _serviceBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        _cfg.ExtraPorts = ExtraPorts.Text.Trim() is { Length: > 0 } p ? p : null;
        // Ticked logins first, in their order, so the list keeps the order they're tried in.
        _cfg.Credentials = _creds.Where(c => c.Selected && c.Entry is not null).Select(c => c.Id).ToList();
        _cfg.SaveLoginsAsCredentials = SaveLogins.IsChecked == true;
        _cfg.FolderPerRange = FolderPerRange.IsChecked == true;
        _cfg.Address = (ScanAddressChoice)Math.Max(0, AddressBox.SelectedIndex);
        _cfg.HideExisting = HideExisting.IsChecked == true;
        try { _settings.Save(); } catch (Exception) { /* kept in memory; saved with the next settings change */ }
    }

    // ── Typed logins ──────────────────────────────────────────────────────────────────────────────────────

    private void OnLoginTyped(object sender, RoutedEventArgs e)
    {
        UserHint.Visibility = UserBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        PassHint.Visibility = PassBox.Password.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        DomainHint.Visibility = DomainBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
    }

    private void OnLoginText(object sender, TextChangedEventArgs e) => OnLoginTyped(sender, e);

    private void OnLoginKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnAddLogin(sender, e);
    }

    private void OnAddLogin(object sender, RoutedEventArgs e)
    {
        var user = UserBox.Text.Trim();
        if (user.Length == 0 || PassBox.Password.Length == 0) { UserBox.Focus(); return; }
        var domain = DomainBox.Text.Trim() is { Length: > 0 } d ? d : null;
        var login = new ScanLogin { UserName = user, Domain = domain, ProtectedPassword = new LocalSecretProtector().Protect(PassBox.Password) };
        _cfg.Logins.Add(login);
        _creds.Add(new ScanCredentialRow { Typed = login, Selected = true });
        UserBox.Text = "";
        PassBox.Password = "";
        UserBox.Focus();
        SaveChoices();
    }

    private void OnRemoveLogin(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ScanCredentialRow { Typed: { } t } row) return;
        _creds.Remove(row);
        _cfg.Logins.Remove(t);
        SaveChoices();
    }

    // ── Scan ──────────────────────────────────────────────────────────────────────────────────────────────

    private async void OnScan(object sender, RoutedEventArgs e)
    {
        if (_scan is not null) { _scan.Cancel(); ScanButton.IsEnabled = false; ScanButton.Content = "Stopping…"; return; }
        if (_main.Store is not { } store || _main.Protector is not { } protector) return;

        // A range typed but not added yet is what you meant to scan.
        if (RangeBox.Text.Trim().Length > 0 && !AddTypedSubnet()) return;
        var targets = _subnets.Where(s => s.Selected).Select(s => new ScanTarget(s.Range, s.Saved.Site, s.Saved.Name is { Length: > 0 } n ? n : null)).ToList();
        if (targets.Count == 0) { Status.Text = "Add a subnet or tick one to scan."; return; }

        var services = ScanService.Catalog.Where(s => _serviceBoxes[s.Id].IsChecked == true).ToList();
        foreach (var port in ScanService.ParsePorts(ExtraPorts.Text))
            if (services.All(s => s.Port != port)) services.Add(ScanService.Catalog.FirstOrDefault(c => c.Port == port) ?? ScanService.Custom(port));
        if (services.Count == 0) { Status.Text = "Tick at least one service to look for."; return; }

        var creds = new List<ScanCredential>();
        var skipped = new List<string>();
        var dpapi = new LocalSecretProtector();
        foreach (var row in _creds.Where(c => c.Selected))
        {
            try
            {
                if (row.Typed is { } t)
                {
                    var pw = t.ProtectedPassword is { Length: > 0 } pp ? dpapi.Unprotect(pp) : null;
                    var (user, domain) = (t.UserName, t.Domain);
                    creds.Add(new ScanCredential(row.Id, row.Name, user, domain, pw, null, null));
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
        UpdateSummary();
        if (_resolving is not null) await _resolving;
        var index = new ScanIndex(store.Entries, _resolved);
        var credNames = _creds.ToDictionary(c => c.Id, c => c.Name);

        var gw = GatewayService.Instance;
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
        if (targets.Any(t => t.Site is not null) && !gw.IsConfigured)
        {
            Status.Text = "Some subnets go through the gateway, which isn't set up on this PC (More > Integrations > Gateway settings).";
            return;
        }

        _scan = new CancellationTokenSource();
        ScanButton.Content = "Stop";
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        Progress.Maximum = Math.Max(1, total);
        _clock.Restart();
        var what = targets.Count == 1 ? targets[0].Label ?? targets[0].Range : $"{targets.Count} subnets";
        Status.Text = $"Scanning {what}…";
        var progress = new Progress<ScanProgress>(p =>
        {
            Progress.Value = p.Done;
            Status.Text = $"Scanning {what} · {p.Done} of {p.Total} addresses · {p.Found} device{(p.Found == 1 ? "" : "s")} found";
        });
        var stopped = false;
        try
        {
            await Task.Run(() => scanner.RunAsync(job, host => Dispatcher.BeginInvoke(() => AddRow(host, index, credNames)), progress, _scan.Token));
        }
        catch (OperationCanceledException) { stopped = true; }
        catch (Exception ex) { Status.Text = $"Scan stopped: {ex.GetBaseException().Message}"; stopped = true; }
        finally
        {
            _scan.Dispose();
            _scan = null;
            ScanButton.IsEnabled = true;
            ScanButton.Content = "Scan";
            Progress.Visibility = Visibility.Hidden;
        }
        // Rows queued by the last hosts land before the summary.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        var devices = _rows.Count;
        var fresh = _rows.Sum(r => r.Services.Count(s => s.CanCreate));
        var secs = _clock.Elapsed.TotalSeconds;
        Status.Text = (stopped ? "Stopped. " : "") +
            $"{devices} device{(devices == 1 ? "" : "s")} on {total} address{(total == 1 ? "" : "es")} in {secs:0} s" +
            (devices > 0 ? $" · {fresh} service{(fresh == 1 ? " is" : "s are")} not in RemoteMan yet" : "") +
            (skipped.Count > 0 ? $" · couldn't read login {string.Join(", ", skipped)} (another vault passphrase?)" : "");
        UpdateSummary();
    }

    private void AddRow(ScanHost host, ScanIndex index, IReadOnlyDictionary<Guid, string> credNames)
    {
        var row = new ScanDeviceRow(host, index, credNames);
        row.Changed += UpdateSummary;
        var at = 0;
        while (at < _rows.Count && ScanRange.CompareHosts(_rows[at].Address, host.Address) < 0) at++;
        _rows.Insert(at, row);
        UpdateSummary();
    }

    // ── Results ───────────────────────────────────────────────────────────────────────────────────────────

    private void OnFilterChanged(object sender, RoutedEventArgs e) => CollectionViewSource.GetDefaultView(_rows)?.Refresh();

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows.Where(r => r.CanSelect)) r.Selected = true;
    }

    private void OnSelectNone(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = false;
    }

    private void UpdateSummary()
    {
        var chosen = _rows.Where(r => r.Services.Any(s => s.Create)).ToList();
        var n = chosen.Sum(r => r.Services.Count(s => s.Create));
        Summary.Text = n == 0 ? "" : $"{chosen.Count} device{(chosen.Count == 1 ? "" : "s")}";
        CreateButton.Content = n == 1 ? "Create 1 entry" : n > 0 ? $"Create {n} entries" : "Create entries";
        CreateButton.IsEnabled = n > 0 && _scan is null;
    }

    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        if (_main.Store is not { } store) return;
        if (!store.IsOnline) { Status.Text = "Offline: entries can be made when the database is back."; return; }
        SaveChoices();
        CreateButton.IsEnabled = false;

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
            FolderId = (FolderBox.SelectedItem as ImportWindow.FolderChoice)?.Id,
            FolderPerRange = FolderPerRange.IsChecked == true,
            Address = (ScanAddressChoice)Math.Max(0, AddressBox.SelectedIndex),
            User = store.User,
        };
        var plan = ScanImport.Plan(choices, store.Entries, options, id => id is { } g && store.Get(g) is { } f ? store.GatewayFor(f) : null);
        if (_main.Protector is { } protector)
            plan = ScanImport.WithTypedLogins(plan, _typedUsed, SaveLogins.IsChecked == true, options.FolderId, store.Entries, protector, store.User);
        // Only icons this version can draw.
        foreach (var entry in plan.NewEntries.Where(x => x.Icon is not null && VendorMarks.Find(x.Icon) is null)) entry.Icon = null;
        try
        {
            var all = plan.NewFolders.Concat(plan.NewEntries).ToList();
            var saved = await _main.SaveImportedAsync(all, new Progress<int>(n => Summary.Text = $"Saving {n} of {all.Count}…"));
            var made = plan.NewEntries.Count;
            _main.Message = $"Network scan: made {made} entr{(made == 1 ? "y" : "ies")} for {choices.Count} device{(choices.Count == 1 ? "" : "s")}";
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Status.Text = $"Couldn't save: {ex.Message}";
            CreateButton.IsEnabled = true;
        }
    }
}
