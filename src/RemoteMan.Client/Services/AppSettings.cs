using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteMan.Core.Integrations.Oxidized;
using RemoteMan.Core.Integrations.Zabbix;
using RemoteMan.Core.Storage;

namespace RemoteMan.App.Services;

public static class AppPaths
{
    public static string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "RemoteMan");
    public static string Settings => Path.Combine(Root, "settings.json");
    public static string LocalDb => Path.Combine(Root, "local.db");
    public static string KnownHosts => Path.Combine(Root, "known_hosts.json");
    public static string WebViewData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "RemoteMan", "WebView2");
}

/// <summary>Per-user settings. Data sources are listed here; the entries live in the sources.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public List<DataSourceConfig> DataSources { get; set; } = new();
    public string? ActiveDataSource { get; set; }
    public int FallbackTimeoutMs { get; set; } = 2000;
    /// <summary>Data sources that already got the built-in snippets, so deleted ones stay deleted.</summary>
    public List<string> SnippetsSeeded { get; set; } = new();
    public BackupSettings Backup { get; set; } = new();
    /// <summary>This PC's RemoteMan gateway enrollment (More > Integrations > Gateway settings). Null = not set up.</summary>
    public GatewayConfig? Gateway { get; set; }

    // Per-user UI state (not shared through the data source).
    public List<Guid> Favorites { get; set; } = new();
    public List<Guid> Recent { get; set; } = new();
    /// <summary>When each recent entry was last opened, for the Dashboard.</summary>
    public Dictionary<Guid, DateTimeOffset> RecentAt { get; set; } = new();
    /// <summary>Dashboard widgets turned off (tiles, protocols, zabbix, favorites, recent, folders, checks).</summary>
    public List<string> DashboardHidden { get; set; } = new();
    /// <summary>Sessions you opened (when and which kind), for the dashboard's connection charts. Last 60 days, this PC only.</summary>
    public List<RemoteMan.Core.Model.ConnectEvent> ConnectLog { get; set; } = new();
    /// <summary>Open Zabbix problems every half hour over the last day, for the dashboard trend.</summary>
    public List<RemoteMan.Core.Model.ProblemSample> ZabbixTrend { get; set; } = new();
    /// <summary>Two panes side by side. Off by default (single pane); a new name so earlier test builds' saved "on" is dropped.</summary>
    public bool SplitPane { get; set; }

    /// <summary>Whether to reopen the tabs and windows that were open when RemoteMan last closed.</summary>
    public ReopenMode ReopenSessions { get; set; } = ReopenMode.Ask;
    /// <summary>Ask "Move X to Y?" before a drag-drop or Move to moves entries in the tree (accidental drags are easy).</summary>
    public bool ConfirmMoves { get; set; } = true;

    /// <summary>Colour theme id ("graphite", "midnight", …; see Themes in each UI). Takes effect on the next start.</summary>
    public string Theme { get; set; } = "graphite";
    /// <summary>Light and shadow on the controls (Flat, Subtle, Raised). Takes effect on the next start.</summary>
    public Shading Shading { get; set; } = Shading.Subtle;
    /// <summary>SSH and web tabs draw sRGB colours unmanaged, so they look saturated on wide-gamut screens. Takes effect on the next start.</summary>
    public bool VividColors { get; set; } = true;
    /// <summary>Light or dark websites in web tabs (what sites see as prefers-color-scheme). Entries can choose their own.</summary>
    public RemoteMan.Core.Model.WebColorScheme WebColorScheme { get; set; } = RemoteMan.Core.Model.WebColorScheme.Dark;
    /// <summary>What was open at the last exit (kept up to date while running, so a crash still leaves it).</summary>
    public List<OpenSessionRecord> LastSessions { get; set; } = new();

    /// <summary>Delete chat messages older than this many days (0 keeps them). Any PC with a shorter setting deletes for everyone.</summary>
    public int ChatRetentionDays { get; set; } = 365;
    /// <summary>Shared sessions: relay "host:port" for teammates on other networks. Empty = the database server on port 47120.</summary>
    public string? ShareRelay { get; set; }
    /// <summary>Whether the chat drawer was open at the last exit.</summary>
    public bool ChatOpen { get; set; }

    /// <summary>This PC's Zabbix settings. The data source's shared settings win (see <see cref="IntegrationSettings"/>);
    /// these are what earlier versions saved, moved up the first time a data source has none, and what the setup window fills in.</summary>
    public ZabbixConfig Zabbix { get; set; } = new();
    /// <summary>This PC's Oxidized settings; see <see cref="Zabbix"/>.</summary>
    public OxidizedConfig Oxidized { get; set; } = new();
    /// <summary>Data sources where you chose to keep this PC's integration settings instead of sharing them (so you aren't asked again).</summary>
    public List<string> IntegrationsKeptLocal { get; set; } = new();
    /// <summary>Data sources the setup window changed the integrations for: they are saved there the next time it opens.</summary>
    public List<string> IntegrationsPending { get; set; } = new();

    /// <summary>AI apps (Claude, VS Code…) using RemoteMan as an MCP server, and what they may do.</summary>
    public McpSettings Mcp { get; set; } = new();

    /// <summary>Network scan: saved subnets and the last choices (this PC only).</summary>
    public ScannerSettings Scanner { get; set; } = new();

    public DataSourceConfig Active =>
        DataSources.FirstOrDefault(d => d.Name == ActiveDataSource) ?? DataSources[0];

    public static AppSettings Load()
    {
        AppSettings s;
        try { s = File.Exists(AppPaths.Settings) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.Settings), Json) ?? new() : new(); }
        catch (JsonException) { s = new(); }
        if (s.DataSources.Count == 0)
            s.DataSources.Add(new DataSourceConfig { Name = "Local", Kind = DataSourceKind.Sqlite, ConnectionStrings = { AppPaths.LocalDb } });
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.Root);
        File.WriteAllText(AppPaths.Settings, JsonSerializer.Serialize(this, Json));
    }
}

public enum ReopenMode { Ask, Always, Never }

/// <summary>What the network scan window remembers between scans.</summary>
public sealed class ScannerSettings
{
    public List<SavedSubnet> Subnets { get; set; } = new();
    /// <summary>Service ids from <see cref="RemoteMan.Core.Discovery.ScanService.Catalog"/>; null = the defaults.</summary>
    public List<string>? Services { get; set; }
    public string? ExtraPorts { get; set; }
    /// <summary>Credential entries to try, in order (ids of the open data source; unknown ids are ignored).</summary>
    public List<Guid> Credentials { get; set; } = new();
    public bool FolderPerRange { get; set; }
    public RemoteMan.Core.Discovery.ScanAddressChoice Address { get; set; }
    public bool HideExisting { get; set; }
    /// <summary>User names and passwords typed into the scan window, tried after the ticked credentials.</summary>
    public List<ScanLogin> Logins { get; set; } = new();
    /// <summary>A typed login that works becomes a credential entry (linked), instead of being typed into each entry.</summary>
    public bool SaveLoginsAsCredentials { get; set; } = true;
}

/// <summary>A login typed into the scan window. The password is encrypted for this Windows user (DPAPI).</summary>
public sealed class ScanLogin
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserName { get; set; } = "";
    public string? Domain { get; set; }
    public string? ProtectedPassword { get; set; }
    public bool Selected { get; set; } = true;
}

public sealed class SavedSubnet
{
    /// <summary>"10.0.10.0/24", "10.0.10.20-60", several separated by commas.</summary>
    public string Range { get; set; } = "";
    /// <summary>Optional label ("Lab"), also the folder name with "a folder per subnet".</summary>
    public string? Name { get; set; }
    /// <summary>Gateway site to scan it through; null = directly from this PC.</summary>
    public string? Site { get; set; }
    public bool Selected { get; set; } = true;
}

/// <summary>How far AI apps may go in SSH, Telnet and serial sessions.</summary>
public enum McpTerminalAccess { Off = 0, Read = 1, Type = 2, Run = 3 }

/// <summary>RemoteMan as an MCP server for AI apps. Off until switched on; secrets are never shared whatever is set here.</summary>
public sealed class McpSettings
{
    public bool Enabled { get; set; }
    /// <summary>Read terminal output, type into it (the user presses Enter), or also run commands.</summary>
    public McpTerminalAccess Terminal { get; set; } = McpTerminalAccess.Type;
    public bool OpenConnections { get; set; } = true;
    /// <summary>Oxidized config text: can hold password hashes and keys, so off unless the user allows it.</summary>
    public bool DeviceConfigs { get; set; }
}

/// <summary>One tab or session window that was open: the entry, which pane, and whether it was the shown tab.</summary>
public sealed class OpenSessionRecord
{
    public Guid EntryId { get; set; }
    public int Pane { get; set; }
    public bool Active { get; set; }
}

/// <summary>Zabbix connection, stored in the data source for everyone on it. The links between entries and Zabbix hosts live on the entries.</summary>
public sealed class ZabbixConfig
{
    public bool Enabled { get; set; }
    public string Url { get; set; } = "";
    /// <summary>API token: encrypted with the data source's vault key when stored there, DPAPI-protected in this PC's own settings.</summary>
    public string? ProtectedToken { get; set; }
    /// <summary>SSH entry to tunnel the API calls through; null = connect directly.</summary>
    public Guid? JumpHostEntryId { get; set; }
    public bool IgnoreCertificateErrors { get; set; } = true;
    public int PollSeconds { get; set; } = 30;
    public ZabbixSeverity MinimumSeverity { get; set; } = ZabbixSeverity.Warning;
    public bool MatchByAddress { get; set; } = true;
    public bool MatchByName { get; set; } = true;
    public bool IgnoreBracketSuffix { get; set; } = true;

    public bool IsConfigured => Enabled && Url.Length > 0 && !string.IsNullOrEmpty(ProtectedToken);

    public ZabbixMatchOptions MatchOptions => new() { ByAddress = MatchByAddress, ByName = MatchByName, IgnoreBracketSuffix = IgnoreBracketSuffix };
}

/// <summary>NetBox connection, stored in the data source for everyone on it. RemoteMan keeps NetBox up to date; links live on the entries.</summary>
public sealed class NetBoxConfig
{
    public bool Enabled { get; set; }
    /// <summary>NetBox's address, e.g. https://netbox.lab.local.</summary>
    public string Url { get; set; } = "";
    /// <summary>API token, encrypted with the data source's vault key.</summary>
    public string? ProtectedToken { get; set; }
    /// <summary>SSH entry to tunnel the API calls through; null = connect directly.</summary>
    public Guid? JumpHostEntryId { get; set; }
    public bool IgnoreCertificateErrors { get; set; } = true;
    /// <summary>Where new devices and VMs go.</summary>
    public long? SiteId { get; set; }
    public string? SiteName { get; set; }
    /// <summary>The NetBox cluster for the Proxmox VMs and containers.</summary>
    public long? ClusterId { get; set; }
    public string? ClusterName { get; set; }

    // ---- Proxmox into NetBox ----
    /// <summary>The Proxmox entry (console or web) whose host and login RemoteMan reads the cluster with; null = no Proxmox sync.</summary>
    public Guid? ProxmoxEntryId { get; set; }
    /// <summary>Sync every 15 minutes from whichever RemoteMan is open. The first runs are dry runs until someone presses Sync now.</summary>
    public bool SyncEnabled { get; set; } = true;
    public bool SyncInterfaces { get; set; } = true;
    public bool SyncAddresses { get; set; } = true;
    public bool SyncGuestAgent { get; set; } = true;
    public bool SyncDisks { get; set; } = true;
    public bool SyncHostInterfaces { get; set; } = true;
    public bool SyncTags { get; set; } = true;
    public bool SyncPrefixes { get; set; }
    public bool SyncTemplates { get; set; }
    public bool SyncNotes { get; set; }

    public bool IsConfigured => Enabled && Url.Length > 0 && !string.IsNullOrEmpty(ProtectedToken);
    public bool CanSyncProxmox => IsConfigured && ProxmoxEntryId is not null;

    public RemoteMan.Core.Integrations.Proxmox.ProxmoxInventoryOptions InventoryOptions => new()
    {
        Interfaces = SyncInterfaces, GuestAgent = SyncGuestAgent, Disks = SyncDisks, HostInterfaces = SyncHostInterfaces,
        IncludeTemplates = SyncTemplates, IncludeNotes = SyncNotes,
    };

    public RemoteMan.Core.Integrations.NetBox.NetBoxSyncOptions SyncOptions => new()
    {
        SiteId = SiteId ?? 0, ClusterId = ClusterId, Addresses = SyncAddresses, Prefixes = SyncPrefixes, Tags = SyncTags,
    };
}

/// <summary>Oxidized connection (config backups of network gear), stored in the data source for everyone on it. Hand-made links live on the entries.</summary>
public sealed class OxidizedConfig
{
    public bool Enabled { get; set; }
    /// <summary>Oxidized's web page, e.g. https://oxidized.lab.local or http://10.0.0.5:8888.</summary>
    public string Url { get; set; } = "";
    /// <summary>Basic auth in front of Oxidized (nginx, Apache). Empty = no login.</summary>
    public string? UserName { get; set; }
    /// <summary>Encrypted with the data source's vault key when stored there, DPAPI-protected in this PC's own settings.</summary>
    public string? ProtectedPassword { get; set; }
    public Guid? JumpHostEntryId { get; set; }
    public bool IgnoreCertificateErrors { get; set; } = true;
    /// <summary>How often the node list (last backup and status) is refreshed.</summary>
    public int PollMinutes { get; set; } = 5;
    public bool MatchByAddress { get; set; } = true;
    public bool MatchByName { get; set; } = true;
    public bool IgnoreBracketSuffix { get; set; } = true;

    // --- Oxidized's device list from the RemoteMan server (read by rmserver/oxidized.py too) ---
    /// <summary>"None" or "TopFolder": the Oxidized group of entries that aren't in Oxidized yet.</summary>
    public string FeedGroup { get; set; } = nameof(OxidizedFeedGroup.None);
    /// <summary>Oxidized model for entries no tag, icon or "Oxidized model" field gives one; empty = Oxidized's own default.</summary>
    public string? FeedDefaultModel { get; set; }
    /// <summary>SSH entries with this tag aren't sent.</summary>
    public string? FeedExcludeTag { get; set; } = OxidizedFeed.DefaultLeaveOutTag;
    /// <summary>Send each entry's login (sealed for the server) so Oxidized logs in with it.</summary>
    public bool FeedSendLogins { get; set; } = true;
    /// <summary>New SSH entries go to Oxidized by themselves; off = only entries ticked in the device list.</summary>
    public bool FeedAutoAdd { get; set; } = true;

    public bool IsConfigured => Enabled && Url.Length > 0;

    public OxidizedFeedOptions FeedOptions => new(
        Enum.TryParse<OxidizedFeedGroup>(FeedGroup, true, out var g) ? g : OxidizedFeedGroup.None,
        FeedDefaultModel, FeedExcludeTag, FeedSendLogins);

    public OxidizedMatchOptions MatchOptions => new() { ByAddress = MatchByAddress, ByName = MatchByName, IgnoreBracketSuffix = IgnoreBracketSuffix };
}

/// <summary>Automatic daily backup of the active data source to an encrypted .rmx file.</summary>
public sealed class BackupSettings
{
    public bool Enabled { get; set; }
    /// <summary>Empty = %APPDATA%\RemoteMan\backups.</summary>
    public string? Folder { get; set; }
    public int Keep { get; set; } = 14;
    public bool IncludeSecrets { get; set; } = true;
    public DateTimeOffset? LastBackup { get; set; }
}

/// <summary>The relay and this device's token (DPAPI-protected, so the file alone is no use on another PC).</summary>
public sealed class GatewayConfig
{
    public string Url { get; set; } = "";
    public string Token { get; set; } = "";
    public string? Device { get; set; }
    /// <summary>The status box's switch: Auto (default), Connected (always through the gateway) or Disconnected (direct only).</summary>
    public GatewayMode Mode { get; set; }
}

public enum GatewayMode { Auto, Connected, Disconnected }
