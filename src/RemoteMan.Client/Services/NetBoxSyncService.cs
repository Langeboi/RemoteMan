using RemoteMan.Core.Integrations.NetBox;
using RemoteMan.Core.Integrations.Proxmox;
using RemoteMan.Core.Model;
using RemoteMan.Core.Security;
using RemoteMan.Core.Storage;

namespace RemoteMan.App.Services;

/// <summary>
/// The Proxmox sync's shared state (remoteman_settings row "netbox.sync"): the lease that lets one RemoteMan write at a
/// time, whether someone has pressed Sync now yet (until then automatic runs are dry runs), and the last result.
/// </summary>
public sealed class NetBoxSyncState
{
    /// <summary>The RemoteMan that holds the lease: user@machine#process.</summary>
    public string? Holder { get; set; }
    public string? HolderName { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>Someone pressed Sync now: automatic runs write to NetBox from then on.</summary>
    public bool Armed { get; set; }
    public string? ArmedBy { get; set; }

    // ---- the last run ----
    public bool DryRun { get; set; }
    public bool Manual { get; set; }
    public int Creates { get; set; }
    public int Updates { get; set; }
    /// <summary>Changes made (equal to Creates + Updates unless it stopped on an error).</summary>
    public int Done { get; set; }
    public string? Error { get; set; }
    public int Guests { get; set; }
    public int Hosts { get; set; }
    public List<string> Changes { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    /// <summary>NetBox VM id for each Proxmox VM id, for Open in NetBox on Proxmox console entries.</summary>
    public Dictionary<int, long> GuestIds { get; set; } = [];

    public bool Running(DateTimeOffset now) => StartedAt is { } s && (FinishedAt is null || FinishedAt < s) && now - s < NetBoxSyncService.LeaseLength;

    /// <summary>One line for the settings box.</summary>
    public string Summary()
    {
        if (FinishedAt is not { } at) return Running(DateTimeOffset.UtcNow) ? $"{HolderName} is syncing now…" : "Not synced yet.";
        var when = at.ToLocalTime().ToString("g");
        var who = Manual ? $" by {HolderName}" : "";
        var what = Creates + Updates == 0 ? "NetBox already matched Proxmox" : DryRun
            ? $"would create {Creates} and update {Updates}"
            : $"created and updated {Done} of {Creates + Updates}";
        return $"{(DryRun ? "Dry run" : "Synced")} {when}{who}: {Hosts} hosts, {Guests} VMs and containers; {what}." +
               (Error is { } e ? $" Stopped: {e}" : "") + (Warnings.Count > 0 ? $" {Warnings.Count} notes." : "");
    }
}

/// <summary>Runs the Proxmox sync: reads Proxmox through the chosen entry, plans the NetBox changes and makes them.</summary>
public sealed class NetBoxSyncService(IntegrationSettings shared, EntryStore store, ISecretProtector protector)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    /// <summary>A lease older than this is taken to be from a RemoteMan that closed mid-sync.</summary>
    public static readonly TimeSpan LeaseLength = TimeSpan.FromMinutes(10);

    private readonly string _me = $"{store.User}@{store.Machine}#{Environment.ProcessId}";

    /// <summary>The result of one run, for the settings box.</summary>
    public sealed record Outcome(NetBoxSyncState State, bool Shared);

    /// <summary>
    /// Automatic run: when the last one is 15 minutes old and nobody else is syncing, takes the lease and syncs
    /// (dry run until someone has pressed Sync now). Null when it wasn't this RemoteMan's turn.
    /// </summary>
    public async Task<Outcome?> TickAsync(CancellationToken ct)
    {
        var cfg = shared.NetBox;
        if (!cfg.CanSyncProxmox || !cfg.SyncEnabled || shared.NetBoxToken is not { } token || !shared.CanShareSync) return null;
        var state = await shared.ReadNetBoxSyncAsync(ct) ?? new NetBoxSyncState();
        var now = DateTimeOffset.UtcNow;
        if (state.Running(now) || (state.StartedAt is { } s && now - s < Interval - TimeSpan.FromSeconds(30))) return null;
        if (await ClaimAsync(state, ct) is not { } mine) return null;
        return await RunCoreAsync(cfg, token, apply: mine.Armed, manual: false, mine, null, ct);
    }

    /// <summary>Sync now (<paramref name="apply"/>) or Preview, with the settings as they are in the box.</summary>
    public async Task<Outcome> RunNowAsync(NetBoxConfig cfg, string token, bool apply, IProgress<string>? progress, CancellationToken ct)
    {
        NetBoxSyncState? mine = null;
        if (shared.CanShareSync)
        {
            var state = await shared.ReadNetBoxSyncAsync(ct) ?? new NetBoxSyncState();
            if (state.Running(DateTimeOffset.UtcNow) && state.Holder != _me)
                throw new InvalidOperationException($"{state.HolderName} is syncing right now. Try again in a minute.");
            mine = await ClaimAsync(state, ct) ?? throw new InvalidOperationException("Another RemoteMan started syncing at the same moment. Try again in a minute.");
        }
        return await RunCoreAsync(cfg, token, apply, manual: true, mine, progress, ct);
    }

    /// <summary>Writes this RemoteMan in as the holder, waits, and reads back: whoever wrote last has the lease.</summary>
    private async Task<NetBoxSyncState?> ClaimAsync(NetBoxSyncState state, CancellationToken ct)
    {
        state.Holder = _me;
        state.HolderName = store.User;
        state.StartedAt = DateTimeOffset.UtcNow;
        try { await shared.SaveNetBoxSyncAsync(state, ct); }
        catch (UnauthorizedAccessException) { return null; }
        await Task.Delay(TimeSpan.FromSeconds(2) + TimeSpan.FromMilliseconds(Random.Shared.Next(500)), ct);
        var back = await shared.ReadNetBoxSyncAsync(ct);
        return back?.Holder == _me ? back : null;
    }

    private async Task<Outcome> RunCoreAsync(NetBoxConfig cfg, string token, bool apply, bool manual, NetBoxSyncState? lease,
        IProgress<string>? progress, CancellationToken ct)
    {
        var state = lease ?? new NetBoxSyncState { HolderName = store.User };
        state.Manual = manual;
        state.DryRun = !apply;
        state.Error = null;
        state.Changes = [];
        state.Warnings = [];
        state.Creates = state.Updates = state.Done = state.Guests = state.Hosts = 0;
        try
        {
            progress?.Report("Reading Proxmox…");
            PveSnapshot pve;
            using (var px = ConnectProxmox(cfg))
                pve = await ProxmoxInventory.ReadAsync(px, cfg.InventoryOptions, ct);
            state.Hosts = pve.Nodes.Count;
            state.Guests = pve.Guests.Count;
            state.Warnings.AddRange(pve.Warnings);

            progress?.Report("Comparing with NetBox…");
            using var nb = await NetBoxConnector.ConnectAsync(cfg, token, store, protector, ct);
            var plan = await NetBoxSync.PlanAsync(nb, pve, cfg.SyncOptions, ct);
            state.Creates = plan.Creates;
            state.Updates = plan.Updates;
            state.Changes = plan.Describe().Take(500).ToList();
            state.Warnings.AddRange(plan.Warnings);
            if (apply)
            {
                var result = await plan.ApplyAsync(nb, progress, ct);
                state.Done = result.Done;
                state.Error = result.Error;
                state.GuestIds = new(result.Guests);
                if (manual) { state.Armed = true; state.ArmedBy = store.User; }
            }
            else
            {
                // A dry run still learns which NetBox VM each Proxmox VM already is.
                state.GuestIds = plan.Guests.Where(g => g.Value is long).ToDictionary(g => g.Key, g => (long)g.Value);
            }
        }
        catch (OperationCanceledException) { state.Error = "Cancelled."; }
        catch (Exception ex) when (ex is ProxmoxApiException or NetBoxApiException or InvalidOperationException or System.Net.Http.HttpRequestException)
        {
            state.Error = ex.Message;
        }
        state.Warnings = state.Warnings.Take(200).ToList();
        state.FinishedAt = DateTimeOffset.UtcNow;
        var saved = false;
        if (lease is not null)
        {
            try { await shared.SaveNetBoxSyncAsync(state, CancellationToken.None); saved = true; }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return new Outcome(state, saved);
    }

    /// <summary>A Proxmox API client from the chosen entry: its host and port, its login, through the gateway when off-site.</summary>
    private ProxmoxApiClient ConnectProxmox(NetBoxConfig cfg)
    {
        var entry = cfg.ProxmoxEntryId is { } id ? store.Get(id) : null;
        if (entry is null) throw new InvalidOperationException("The Proxmox entry picked in NetBox settings no longer exists. Pick another.");
        var e = store.Effective(entry);
        string host;
        int port;
        bool ignoreCert;
        if (e.Kind == EntryKind.Web && Uri.TryCreate(e.Web?.Url, UriKind.Absolute, out var u))
        {
            host = u.Host;
            port = u.Port;
            ignoreCert = e.Web?.IgnoreCertificateErrors ?? true;
        }
        else
        {
            var ep = e.Endpoints.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Host))
                ?? throw new InvalidOperationException($"{e.Name} has no host to reach Proxmox at.");
            host = ep.Host;
            port = ep.Port > 0 ? ep.Port : 8006;
            ignoreCert = e.Proxmox?.IgnoreCertificateErrors ?? true;
        }
        var cred = Secrets.Resolve(entry, store, protector);
        return new ProxmoxApiClient(host, port, cred.UserName ?? "", cred.Password ?? "", ignoreCert,
            GatewayService.Instance.ViaFor(host, port));
    }
}
