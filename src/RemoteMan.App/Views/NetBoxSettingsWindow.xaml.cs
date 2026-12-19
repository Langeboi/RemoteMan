using System.Windows;
using System.Windows.Media;
using RemoteMan.App.Services;
using RemoteMan.Core.Integrations.NetBox;
using RemoteMan.Core.Model;
using RemoteMan.Core.Security;
using RemoteMan.Core.Storage;

namespace RemoteMan.App.Views;

public partial class NetBoxSettingsWindow : Window
{
    public sealed record Choice<T>(T Value, string Name) { public override string ToString() => Name; }

    private readonly IntegrationSettings? _shared;
    private readonly EntryStore? _store;
    private readonly ISecretProtector? _protector;
    private static readonly Choice<long?> NoChoice = new(null, "Not chosen");

    /// <param name="shared">The open data source's settings, where these are saved for everyone on it.</param>
    public NetBoxSettingsWindow(IntegrationSettings? shared, EntryStore? store, ISecretProtector? protector)
    {
        InitializeComponent();
        _shared = shared;
        _store = store;
        _protector = protector;
        var n = shared?.NetBox ?? new NetBoxConfig();
        ShowSharedNote();

        EnabledBox.IsChecked = n.Enabled || string.IsNullOrEmpty(n.Url);
        UrlBox.Text = n.Url;
        if (!string.IsNullOrEmpty(n.ProtectedToken))
            TokenHint.Text = "A token is saved. Leave this empty to keep it, or paste a new one. " + TokenHint.Text;

        var via = new List<Choice<Guid?>> { new(null, "Direct (or your NAT address)") };
        if (store is not null)
            via.AddRange(store.Entries.Where(e => e.Kind == EntryKind.Ssh).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(e => new Choice<Guid?>(e.Id, $"SSH jump host: {e.Name}" + (e.Endpoints.Count > 0 ? $" ({e.Endpoints[0]})" : ""))));
        ViaBox.ItemsSource = via;
        ViaBox.SelectedItem = via.FirstOrDefault(v => v.Value == n.JumpHostEntryId) ?? via[0];
        IgnoreCertBox.IsChecked = n.IgnoreCertificateErrors;

        // Until a test fills the lists, show what's saved.
        Fill(SiteBox, [], n.SiteId, n.SiteName);
        Fill(ClusterBox, [], n.ClusterId, n.ClusterName);
    }

    private static void Fill(System.Windows.Controls.ComboBox box, IReadOnlyList<NetBoxChoice> choices, long? id, string? name)
    {
        var items = new List<Choice<long?>> { NoChoice };
        items.AddRange(choices.Select(c => new Choice<long?>(c.Id, c.Name)));
        if (id is not null && items.All(i => i.Value != id)) items.Add(new Choice<long?>(id, name ?? $"#{id}"));
        box.ItemsSource = items;
        box.SelectedItem = items.FirstOrDefault(i => i.Value == id) ?? NoChoice;
    }

    private NetBoxConfig Read()
    {
        var site = SiteBox.SelectedItem as Choice<long?>;
        var cluster = ClusterBox.SelectedItem as Choice<long?>;
        return new NetBoxConfig
        {
            Enabled = EnabledBox.IsChecked == true,
            Url = UrlBox.Text.Trim(),
            ProtectedToken = _shared?.NetBox.ProtectedToken,
            JumpHostEntryId = (ViaBox.SelectedItem as Choice<Guid?>)?.Value,
            IgnoreCertificateErrors = IgnoreCertBox.IsChecked == true,
            SiteId = site?.Value,
            SiteName = site?.Value is null ? null : site.Name,
            ClusterId = cluster?.Value,
            ClusterName = cluster?.Value is null ? null : cluster.Name,
        };
    }

    private string? Token => TokenBox.Password.Trim() is { Length: > 0 } t ? t : _shared?.NetBoxToken;

    private void ShowSharedNote()
    {
        if (_shared is null) { SharedNote.Text = "Open a data source first: NetBox settings are saved in it."; SaveButton.IsEnabled = false; }
        else
        {
            var note = _shared.Note(_shared.NetBoxOrigin, _shared.NetBoxRow);
            if (_shared.NetBoxProblem is { } p) note += " " + p;
            if (_shared.WhyNotChangeable is { } why) { note += " " + why; SaveButton.IsEnabled = false; }
            SharedNote.Text = note;
        }
        SharedNoteBox.Visibility = Visibility.Visible;
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        var cfg = Read();
        if (cfg.Url.Length == 0 || Token is not { } token) { Show("Enter the NetBox URL and an API token first.", false); return; }
        TestButton.IsEnabled = false;
        Show("Connecting…", null);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = await NetBoxConnector.ConnectAsync(cfg, token, _store, _protector, cts.Token);
            var status = await client.TestAsync(cts.Token);
            Fill(SiteBox, await client.SitesAsync(cts.Token), cfg.SiteId, cfg.SiteName);
            Fill(ClusterBox, await client.ClustersAsync(cts.Token), cfg.ClusterId, cfg.ClusterName);
            var via = cfg.JumpHostEntryId is not null ? $" through {(ViaBox.SelectedItem as Choice<Guid?>)?.Name.Replace("SSH jump host: ", "")}" : "";
            var untested = new Version(status.Version.Major, status.Version.Minor) > NetBoxClient.Tested
                ? $" This RemoteMan was tested up to NetBox {NetBoxClient.Tested}; newer versions may need an update." : "";
            Show($"Connected to NetBox {status.VersionText}{via}.{untested}", untested.Length == 0);
            ShowFields(status.MissingFields);
        }
        catch (Exception ex) { Show(ex.Message, false); }
        finally { TestButton.IsEnabled = true; }
    }

    private void ShowFields(IReadOnlyList<string> missing)
    {
        FieldsPanel.Visibility = Visibility.Visible;
        if (missing.Count == 0)
        {
            FieldsText.Text = $"Custom fields {NetBoxClient.InventoryField} and {NetBoxClient.ManagementField} are in place.";
            FieldsText.Foreground = (Brush)FindResource("Ok");
            FieldsButton.Visibility = Visibility.Collapsed;
            return;
        }
        FieldsText.Text = $"NetBox is missing the custom field{(missing.Count == 1 ? "" : "s")} {string.Join(" and ", missing)}, " +
                          "where RemoteMan keeps Proxmox details and NAT addresses. Creating them needs the token's permission to add custom fields.";
        FieldsText.Foreground = (Brush)FindResource("Faint");
        FieldsButton.Visibility = Visibility.Visible;
    }

    private async void OnCreateFields(object sender, RoutedEventArgs e)
    {
        var cfg = Read();
        if (cfg.Url.Length == 0 || Token is not { } token) return;
        FieldsButton.IsEnabled = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = await NetBoxConnector.ConnectAsync(cfg, token, _store, _protector, cts.Token);
            await client.CreateFieldsAsync(cts.Token);
            ShowFields(await client.MissingFieldsAsync(cts.Token));
        }
        catch (Exception ex)
        {
            FieldsText.Text = ex.Message;
            FieldsText.Foreground = (Brush)FindResource("Bad");
        }
        finally { FieldsButton.IsEnabled = true; }
    }

    private void Show(string text, bool? ok)
    {
        TestResult.Text = text;
        TestResult.Foreground = ok switch
        {
            true => (Brush)FindResource("Ok"),
            false => (Brush)FindResource("Bad"),
            _ => (Brush)FindResource("Faint"),
        };
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_shared is null) return;
        var typed = TokenBox.Password.Trim();
        var cfg = Read();
        if (cfg.Enabled && cfg.Url.Length > 0)
        {
            try { NetBoxClient.BaseUri(cfg.Url); }
            catch (NetBoxApiException ex) { Show(ex.Message, false); return; }
            if (typed.Length == 0 && _shared.NetBoxToken is null) { Show("Paste an API token to turn this on.", false); return; }
        }
        SaveButton.IsEnabled = false;
        Show("Saving…", null);
        try
        {
            await _shared.SaveNetBoxAsync(cfg, typed.Length > 0 ? typed : null);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Show(ex.Message, false);
            SaveButton.IsEnabled = true;
        }
    }
}
