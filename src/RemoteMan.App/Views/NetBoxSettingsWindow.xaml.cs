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

        var px = new List<Choice<Guid?>> { new(null, "None (no Proxmox sync)") };
        if (store is not null)
            px.AddRange(store.Entries
                .Where(e => e.Kind == EntryKind.Proxmox || (e.Kind == EntryKind.Web && LooksLikeProxmox(e)) || e.Id == n.ProxmoxEntryId)
                .OrderBy(e => e.Kind == EntryKind.Proxmox ? 0 : 1).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(e => new Choice<Guid?>(e.Id, $"{e.Name}" + (e.Kind == EntryKind.Web ? $" ({e.Web?.Url})" : e.Endpoints.Count > 0 ? $" ({e.Endpoints[0]})" : ""))));
        ProxmoxBox.ItemsSource = px;
        ProxmoxBox.SelectedItem = px.FirstOrDefault(p => p.Value == n.ProxmoxEntryId) ?? px[0];
        SyncEnabledBox.IsChecked = n.SyncEnabled;
        SyncInterfacesBox.IsChecked = n.SyncInterfaces;
        SyncAddressesBox.IsChecked = n.SyncAddresses;
        SyncAgentBox.IsChecked = n.SyncGuestAgent;
        SyncDisksBox.IsChecked = n.SyncDisks;
        SyncHostPortsBox.IsChecked = n.SyncHostInterfaces;
        SyncTagsBox.IsChecked = n.SyncTags;
        SyncPrefixesBox.IsChecked = n.SyncPrefixes;
        SyncTemplatesBox.IsChecked = n.SyncTemplates;
        SyncNotesBox.IsChecked = n.SyncNotes;
        if (shared?.NetBoxSync is { } last) ShowSync(last, shared: true);
        else SyncStatus.Text = "Not synced yet. Preview shows what would change.";
        if (shared is null || store is null || protector is null) PreviewButton.IsEnabled = SyncNowButton.IsEnabled = false;
    }

    private static bool LooksLikeProxmox(Entry e) =>
        e.Web?.Url is { } u && (u.Contains(":8006", StringComparison.Ordinal) || e.Name.Contains("proxmox", StringComparison.OrdinalIgnoreCase)
                                || e.Name.Contains("pve", StringComparison.OrdinalIgnoreCase));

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
            ProxmoxEntryId = (ProxmoxBox.SelectedItem as Choice<Guid?>)?.Value,
            SyncEnabled = SyncEnabledBox.IsChecked == true,
            SyncInterfaces = SyncInterfacesBox.IsChecked == true,
            SyncAddresses = SyncAddressesBox.IsChecked == true,
            SyncGuestAgent = SyncAgentBox.IsChecked == true,
            SyncDisks = SyncDisksBox.IsChecked == true,
            SyncHostInterfaces = SyncHostPortsBox.IsChecked == true,
            SyncTags = SyncTagsBox.IsChecked == true,
            SyncPrefixes = SyncPrefixesBox.IsChecked == true,
            SyncTemplates = SyncTemplatesBox.IsChecked == true,
            SyncNotes = SyncNotesBox.IsChecked == true,
        };
    }

    private void OnPreview(object sender, RoutedEventArgs e) => _ = RunSyncAsync(apply: false);

    private void OnSyncNow(object sender, RoutedEventArgs e) => _ = RunSyncAsync(apply: true);

    /// <summary>Preview or Sync now with the settings as they are in the box, saved or not.</summary>
    private async Task RunSyncAsync(bool apply)
    {
        if (_shared is null || _store is null || _protector is null) return;
        var cfg = Read();
        if (cfg.Url.Length == 0 || Token is not { } token) { ShowSyncText("Enter the NetBox URL and an API token first.", false); return; }
        if (cfg.ProxmoxEntryId is null) { ShowSyncText("Pick the Proxmox entry to read the cluster through.", false); return; }
        if (cfg.SiteId is null) { ShowSyncText("Pick a site first (Test connection fills the list).", false); return; }
        PreviewButton.IsEnabled = SyncNowButton.IsEnabled = false;
        ShowSyncText(apply ? "Syncing…" : "Working out what would change…", null);
        var progress = new Progress<string>(t => SyncStatus.Text = t);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var outcome = await new NetBoxSyncService(_shared, _store, _protector).RunNowAsync(cfg, token, apply, progress, cts.Token);
            ShowSync(outcome.State, outcome.Shared);
        }
        catch (Exception ex) { ShowSyncText(ex.Message, false); }
        finally { PreviewButton.IsEnabled = SyncNowButton.IsEnabled = true; }
    }

    private void ShowSync(NetBoxSyncState s, bool shared)
    {
        var armed = s.Armed ? "" : " Automatic runs stay dry runs until someone presses Sync now.";
        if (!shared && s.Manual) armed += " Only you see this result: saving it for others takes the right to change shared settings.";
        ShowSyncText(s.Summary() + armed, s.Error is null ? (s.Creates + s.Updates == 0 || !s.DryRun ? true : null) : false);
        var lines = new List<string>();
        if (s.Changes.Count > 0)
        {
            lines.Add(s.DryRun ? "Would change:" : "Changes:");
            lines.AddRange(s.Changes.Select(c => "  " + c));
        }
        if (s.Warnings.Count > 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add("Notes:");
            lines.AddRange(s.Warnings.Select(w => "  " + w));
        }
        SyncDetails.Text = string.Join(Environment.NewLine, lines);
        SyncDetails.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowSyncText(string text, bool? ok)
    {
        SyncStatus.Text = text;
        SyncStatus.Foreground = ok switch
        {
            true => (Brush)FindResource("Ok"),
            false => (Brush)FindResource("Bad"),
            _ => (Brush)FindResource("Faint"),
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
