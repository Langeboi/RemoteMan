using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.Services;
using RemoteMan.Core.Integrations.Oxidized;
using RemoteMan.Core.Integrations.Zabbix;
using RemoteMan.Core.Model;
using RemoteMan.Core.Security;
using RemoteMan.Core.Storage;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Integrations;

/// <summary>A value with the text a list shows for it.</summary>
public sealed record Choice<T>(T Value, string Name) { public override string ToString() => Name; }

/// <summary>
/// The frame the Zabbix and Oxidized settings share: a note on where they're saved, a form, match options, Test
/// connection, and Save / Cancel. Closes with true when saved.
/// </summary>
public abstract class IntegrationSettingsWindow : Window
{
    protected static IBrush B(string key) => AvaloniaThemes.GetBrush(key);

    protected readonly IntegrationSettings? Shared;
    protected readonly EntryStore? Store;
    protected readonly ISecretProtector? Protector;
    protected readonly CheckBox EnabledBox = new() { FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10), MinWidth = 0 };
    protected readonly TextBox UrlBox = new() { Margin = new Thickness(0, 2) };
    protected readonly ComboBox ViaBox = new() { Margin = new Thickness(0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
    protected readonly CheckBox IgnoreCertBox = new() { Content = "Ignore certificate errors (self-signed)", Margin = new Thickness(0, 4), MinWidth = 0 };
    protected readonly ComboBox PollBox = new() { Margin = new Thickness(0, 2), Width = 160 };
    protected readonly CheckBox ByAddressBox = new() { Margin = new Thickness(0, 3), MinWidth = 0 };
    protected readonly CheckBox ByNameBox = new() { Content = "Entry name against the device name", Margin = new Thickness(0, 3), MinWidth = 0 };
    protected readonly CheckBox BracketBox = new() { Margin = new Thickness(0, 3), MinWidth = 0 };
    protected readonly Button SaveButton = new() { Content = "Save", MinWidth = 76, IsDefault = true, Classes = { "accent" } };
    private readonly Button _test = new() { Content = "Test connection", MinWidth = 120 };
    private readonly TextBlock _result = new() { Text = "Not tested yet", Margin = new Thickness(10, 0, 0, 0), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Grid _grid = new() { ColumnDefinitions = new ColumnDefinitions("130,*") };
    private readonly TextBlock _note = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11 };
    private readonly StackPanel _matches = new();

    protected IntegrationSettingsWindow(string title, IntegrationSettings? shared, EntryStore? store, ISecretProtector? protector)
    {
        Shared = shared;
        Store = store;
        Protector = protector;
        Title = title;
        Width = 600; Height = 660; MinWidth = 480; MinHeight = 460;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UrlBox.FontFamily = (FontFamily?)Application.Current?.FindResource("MonoFont") ?? FontFamily.Default;
        _note.Foreground = B("Muted");
        _result.Foreground = B("Muted");

        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        SaveButton.Click += async (_, _) => await SaveAsync();
        _test.Click += async (_, _) => await TestAsync();
        var foot = new Border
        {
            Background = B("Header"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, Children = { SaveButton, cancel } },
        };
        DockPanel.SetDock(foot, Dock.Bottom);
        var body = new StackPanel { Margin = new Thickness(14, 12) };
        body.Children.Add(new Border
        {
            Background = B("Panel2"), BorderBrush = B("BorderSoft"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 7), Margin = new Thickness(0, 0, 0, 12), Child = _note,
        });
        body.Children.Add(EnabledBox);
        body.Children.Add(_grid);
        body.Children.Add(_matches);
        body.Children.Add(new DockPanel { Margin = new Thickness(0, 12, 0, 0), Children = { _test, _result } });
        Content = new DockPanel { Children = { foot, new ScrollViewer { Content = body, Background = B("Panel") } } };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
    }

    /// <summary>A row of the form: a label (or none) and a control.</summary>
    protected void Row(string? label, Control control)
    {
        var r = _grid.RowDefinitions.Count;
        _grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        if (label is not null)
        {
            var l = new TextBlock { Text = label, Foreground = B("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 10, 4) };
            Grid.SetRow(l, r);
            _grid.Children.Add(l);
        }
        Grid.SetRow(control, r);
        Grid.SetColumn(control, 1);
        _grid.Children.Add(control);
    }

    protected static TextBlock Hint(string text) => new() { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), Foreground = B("Muted") };

    protected void MatchOptions(string header, string savedLink)
    {
        _matches.Children.Add(new TextBlock { Text = header, Foreground = B("Muted"), FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 14, 0, 4) });
        _matches.Children.Add(new CheckBox { Content = savedLink, IsChecked = true, IsEnabled = false, Margin = new Thickness(0, 3), MinWidth = 0 });
        _matches.Children.Add(ByAddressBox);
        _matches.Children.Add(ByNameBox);
        _matches.Children.Add(BracketBox);
    }

    protected void FillVia(string direct, Guid? selected)
    {
        var via = new List<Choice<Guid?>> { new(null, direct) };
        if (Store is not null)
            via.AddRange(Store.Entries.Where(e => e.Kind == EntryKind.Ssh).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(e => new Choice<Guid?>(e.Id, $"SSH jump host: {e.Name}" + (e.Endpoints.Count > 0 ? $" ({e.Endpoints[0]})" : ""))));
        ViaBox.ItemsSource = via;
        ViaBox.SelectedItem = via.FirstOrDefault(v => v.Value == selected) ?? via[0];
    }

    protected Guid? Via => (ViaBox.SelectedItem as Choice<Guid?>)?.Value;
    protected string ViaName => (ViaBox.SelectedItem as Choice<Guid?>)?.Name.Replace("SSH jump host: ", "") ?? "";

    protected void SetNote(string note, bool canSave)
    {
        _note.Text = note;
        SaveButton.IsEnabled = canSave;
    }

    protected void Show(string text, bool? ok)
    {
        _result.Text = text;
        _result.Foreground = ok switch { true => B("Ok"), false => B("Bad"), _ => B("Faint") };
    }

    private async Task TestAsync()
    {
        _test.IsEnabled = false;
        try { await TestCoreAsync(); }
        catch (Exception ex) { Show(ex.Message, false); }
        finally { _test.IsEnabled = true; }
    }

    private async Task SaveAsync()
    {
        if (Shared is null) return;
        SaveButton.IsEnabled = false;
        try
        {
            if (!await SaveCoreAsync()) { SaveButton.IsEnabled = true; return; }
            Tag = true;
            Close(true);
        }
        catch (Exception ex)
        {
            Show(ex.Message, false);
            SaveButton.IsEnabled = true;
        }
    }

    protected abstract Task TestCoreAsync();
    /// <summary>False when something has to be fixed first (the reason is shown).</summary>
    protected abstract Task<bool> SaveCoreAsync();
}

/// <summary>☰ > Integrations > Zabbix settings: saved in the data source for everyone on it.</summary>
public sealed class ZabbixSettingsWindow : IntegrationSettingsWindow
{
    private readonly TextBox _token = new() { PasswordChar = '●', Margin = new Thickness(0, 2) };
    private readonly ComboBox _severity = new() { Margin = new Thickness(0, 2), Width = 200 };

    public ZabbixSettingsWindow(IntegrationSettings? shared, EntryStore? store, ISecretProtector? protector) : base("Zabbix settings", shared, store, protector)
    {
        var z = shared?.Zabbix ?? new ZabbixConfig();
        if (shared is null) SetNote("Open a data source first: Zabbix settings are saved in it.", false);
        else
        {
            var note = shared.Note(shared.ZabbixOrigin, shared.ZabbixRow);
            if (shared.ZabbixProblem is { } p) note += " " + p;
            if (shared.WhyNotChangeable is { } why) note += " " + why;
            SetNote(note, shared.WhyNotChangeable is null);
        }
        EnabledBox.Content = "Show Zabbix health on entries";
        EnabledBox.IsChecked = z.Enabled || string.IsNullOrEmpty(z.Url);
        UrlBox.Text = z.Url;
        ToolTip.SetTip(UrlBox, "The Zabbix frontend address, e.g. https://zabbix.lab.local/zabbix");
        Row("Zabbix URL", UrlBox);
        Row("API token", _token);
        Row(null, Hint((string.IsNullOrEmpty(z.ProtectedToken) ? "" : "A token is saved. Leave this empty to keep it, or paste a new one. ")
            + "Make one in Zabbix under User settings, API tokens. A read-only user is enough. Saved in the data source, encrypted with its vault passphrase."));
        FillVia("Direct (or your NAT address)", z.JumpHostEntryId);
        Row("Connect through", ViaBox);
        Row(null, Hint("With a jump host, RemoteMan tunnels the API calls through that SSH entry, so only the jump host has to reach Zabbix."));
        IgnoreCertBox.IsChecked = z.IgnoreCertificateErrors;
        Row("Certificates", IgnoreCertBox);
        var polls = new[] { 15, 30, 60, 120, 300 }.Select(s => new Choice<int>(s, s < 60 ? $"{s} seconds" : s == 60 ? "1 minute" : $"{s / 60} minutes")).ToList();
        PollBox.ItemsSource = polls;
        PollBox.SelectedItem = polls.FirstOrDefault(p => p.Value == z.PollSeconds) ?? polls[1];
        Row("Refresh every", PollBox);
        var sev = new[]
        {
            new Choice<ZabbixSeverity>(ZabbixSeverity.Information, "Information and up"),
            new Choice<ZabbixSeverity>(ZabbixSeverity.Warning, "Warning and up"),
            new Choice<ZabbixSeverity>(ZabbixSeverity.Average, "Average and up"),
            new Choice<ZabbixSeverity>(ZabbixSeverity.High, "High and up"),
        };
        _severity.ItemsSource = sev;
        _severity.SelectedItem = sev.FirstOrDefault(s => s.Value == z.MinimumSeverity) ?? sev[1];
        Row("Show problems from", _severity);
        ByAddressBox.Content = "Host or IP address against Zabbix interfaces";
        ByNameBox.Content = "Entry name against Zabbix host name or visible name";
        BracketBox.Content = "Ignore name suffixes in brackets, like \"dc01 (Domain controller)\"";
        ByAddressBox.IsChecked = z.MatchByAddress;
        ByNameBox.IsChecked = z.MatchByName;
        BracketBox.IsChecked = z.IgnoreBracketSuffix;
        MatchOptions("Match entries to Zabbix hosts by", "Saved link (entries imported or linked by hand)");
        Opened += (_, _) => UrlBox.Focus();
    }

    private ZabbixConfig Read() => new()
    {
        Enabled = EnabledBox.IsChecked == true,
        Url = (UrlBox.Text ?? "").Trim(),
        ProtectedToken = Shared?.Zabbix.ProtectedToken,
        JumpHostEntryId = Via,
        IgnoreCertificateErrors = IgnoreCertBox.IsChecked == true,
        PollSeconds = (PollBox.SelectedItem as Choice<int>)?.Value ?? 30,
        MinimumSeverity = (_severity.SelectedItem as Choice<ZabbixSeverity>)?.Value ?? ZabbixSeverity.Warning,
        MatchByAddress = ByAddressBox.IsChecked == true,
        MatchByName = ByNameBox.IsChecked == true,
        IgnoreBracketSuffix = BracketBox.IsChecked == true,
    };

    private string Typed => (_token.Text ?? "").Trim();
    private string? Token => Typed.Length > 0 ? Typed : Shared?.ZabbixToken;

    protected override async Task TestCoreAsync()
    {
        var cfg = Read();
        if (cfg.Url.Length == 0 || Token is not { } token) { Show("Enter the Zabbix URL and an API token first.", false); return; }
        Show("Connecting…", null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = await ZabbixConnector.ConnectAsync(cfg, token, Store, Protector, cts.Token);
        var hosts = await client.GetHostsAsync(cts.Token);
        var matcher = new ZabbixMatcher(hosts, cfg.MatchOptions);
        var matched = Store?.Entries.Count(x => x.IsConnectable && matcher.Match(x) is not null) ?? 0;
        var via = cfg.JumpHostEntryId is not null ? $" through {ViaName}" : "";
        Show($"Connected to Zabbix {client.Version}{via}. {hosts.Count} hosts, {matched} match entries.", true);
    }

    protected override async Task<bool> SaveCoreAsync()
    {
        var cfg = Read();
        if (cfg.Enabled && cfg.Url.Length > 0)
        {
            try { ZabbixClient.ApiEndpoint(cfg.Url); }
            catch (ZabbixApiException ex) { Show(ex.Message, false); return false; }
            if (Typed.Length == 0 && Shared!.ZabbixToken is null) { Show("Paste an API token to turn this on.", false); return false; }
        }
        Show("Saving…", null);
        await Shared!.SaveZabbixAsync(cfg, Typed.Length > 0 ? Typed : null);
        return true;
    }
}

/// <summary>☰ > Integrations > Oxidized settings: saved in the data source for everyone on it.</summary>
public sealed class OxidizedSettingsWindow : IntegrationSettingsWindow
{
    private readonly TextBox _user = new() { Margin = new Thickness(0, 2) };
    private readonly TextBox _password = new() { PasswordChar = '●', Margin = new Thickness(0, 2) };

    public OxidizedSettingsWindow(IntegrationSettings? shared, EntryStore? store, ISecretProtector? protector) : base("Oxidized settings", shared, store, protector)
    {
        var o = shared?.Oxidized ?? new OxidizedConfig();
        if (shared is null) SetNote("Open a data source first: Oxidized settings are saved in it.", false);
        else
        {
            var note = shared.Note(shared.OxidizedOrigin, shared.OxidizedRow);
            if (shared.OxidizedProblem is { } p) note += " " + p;
            if (shared.WhyNotChangeable is { } why) note += " " + why;
            SetNote(note, shared.WhyNotChangeable is null);
        }
        EnabledBox.Content = "Show config backups on entries";
        EnabledBox.IsChecked = o.Enabled || string.IsNullOrEmpty(o.Url);
        UrlBox.Text = o.Url;
        ToolTip.SetTip(UrlBox, "Oxidized's web page, e.g. https://oxidized.lab.local or http://10.0.0.5:8888");
        Row("Oxidized URL", UrlBox);
        Row(null, Hint("The address of Oxidized's web page (oxidized-web), for example http://10.0.0.5:8888."));
        _user.Text = o.UserName ?? "";
        Row("Username", _user);
        Row("Password", _password);
        Row(null, Hint(string.IsNullOrEmpty(o.ProtectedPassword)
            ? "Only if Oxidized sits behind a login (basic auth in nginx or Apache). Leave both empty otherwise. Saved in the data source, encrypted with its vault passphrase."
            : "A password is saved. Leave this empty to keep it, or type a new one. Clear the username to stop using a login."));
        FillVia("Direct", o.JumpHostEntryId);
        Row("Connect through", ViaBox);
        Row(null, Hint("With a jump host, RemoteMan tunnels the calls through that SSH entry, so only the jump host has to reach Oxidized."));
        IgnoreCertBox.IsChecked = o.IgnoreCertificateErrors;
        Row("Certificates", IgnoreCertBox);
        var polls = new[] { 1, 2, 5, 15, 30, 60 }.Select(m => new Choice<int>(m, m == 1 ? "1 minute" : m == 60 ? "1 hour" : $"{m} minutes")).ToList();
        PollBox.ItemsSource = polls;
        PollBox.SelectedItem = polls.FirstOrDefault(p => p.Value == o.PollMinutes) ?? polls[2];
        Row("Refresh every", PollBox);
        ByAddressBox.Content = "Host or IP address against the device's IP";
        BracketBox.Content = "Ignore name suffixes in brackets, like \"core-sw01 (Core)\"";
        ByAddressBox.IsChecked = o.MatchByAddress;
        ByNameBox.IsChecked = o.MatchByName;
        BracketBox.IsChecked = o.IgnoreBracketSuffix;
        MatchOptions("Match entries to Oxidized devices by", "Saved link (entries linked by hand)");
        Opened += (_, _) => UrlBox.Focus();
    }

    private OxidizedConfig Read()
    {
        var user = (_user.Text ?? "").Trim();
        return new()
        {
            Enabled = EnabledBox.IsChecked == true,
            Url = (UrlBox.Text ?? "").Trim(),
            UserName = user.Length == 0 ? null : user,
            ProtectedPassword = user.Length == 0 ? null : Shared?.Oxidized.ProtectedPassword,
            JumpHostEntryId = Via,
            IgnoreCertificateErrors = IgnoreCertBox.IsChecked == true,
            PollMinutes = (PollBox.SelectedItem as Choice<int>)?.Value ?? 5,
            MatchByAddress = ByAddressBox.IsChecked == true,
            MatchByName = ByNameBox.IsChecked == true,
            IgnoreBracketSuffix = BracketBox.IsChecked == true,
            // Set in the Oxidized device list window; kept as they are here.
            FeedGroup = Shared?.Oxidized.FeedGroup ?? nameof(OxidizedFeedGroup.None),
            FeedDefaultModel = Shared?.Oxidized.FeedDefaultModel,
            FeedExcludeTag = Shared?.Oxidized.FeedExcludeTag ?? OxidizedFeed.DefaultLeaveOutTag,
            FeedSendLogins = Shared?.Oxidized.FeedSendLogins ?? true,
            FeedAutoAdd = Shared?.Oxidized.FeedAutoAdd ?? true,
        };
    }

    private string Typed => _password.Text ?? "";
    private string? Password => Typed.Length > 0 ? Typed : Shared?.OxidizedPassword;

    protected override async Task TestCoreAsync()
    {
        var cfg = Read();
        if (cfg.Url.Length == 0) { Show("Enter the Oxidized URL first.", false); return; }
        Show("Connecting…", null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var client = await OxidizedConnector.ConnectAsync(cfg, cfg.UserName is null ? null : Password, Store, Protector, cts.Token);
        var nodes = await client.GetNodesAsync(cts.Token);
        var matcher = new OxidizedMatcher(nodes, cfg.MatchOptions);
        var matched = Store?.Entries.Count(x => x.IsConnectable && matcher.Match(x) is not null) ?? 0;
        var failing = nodes.Count(n => n.IsFailing);
        var git = "";
        if (nodes.FirstOrDefault(n => n.IsOk) is { } sample)
            git = (await client.GetVersionsAsync(sample, cts.Token)).Count > 0 ? " Version history is available." : " No version history (Oxidized's git output is off), only the latest config.";
        Show($"Connected. {nodes.Count} device{(nodes.Count == 1 ? "" : "s")}, {failing} failing, {matched} match entries.{git}", true);
    }

    protected override async Task<bool> SaveCoreAsync()
    {
        var cfg = Read();
        if (cfg.Enabled && cfg.Url.Length > 0)
        {
            try { OxidizedClient.BaseUri(cfg.Url); }
            catch (OxidizedApiException ex) { Show(ex.Message, false); return false; }
        }
        Show("Saving…", null);
        await Shared!.SaveOxidizedAsync(cfg, Typed.Length > 0 ? Typed : null);
        return true;
    }
}
