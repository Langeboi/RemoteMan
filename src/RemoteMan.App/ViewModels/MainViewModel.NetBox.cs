using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteMan.App.Services;
using RemoteMan.Core.Integrations.NetBox;
using RemoteMan.Core.Model;

namespace RemoteMan.App.ViewModels;

/// <summary>NetBox: its settings box and Open in NetBox on every entry. Everything else about the lab is shown in NetBox itself.</summary>
public sealed partial class MainViewModel
{
    private static readonly NetBoxConfig NoNetBox = new();
    private static readonly TimeSpan NetBoxRemember = TimeSpan.FromMinutes(2);

    private NetBoxClient? _netBox;
    private string? _netBoxClientStamp;
    /// <summary>What was found for each entry lately, keyed by what the lookup depends on so an edit looks again.</summary>
    private readonly Dictionary<Guid, (string Key, DateTime At, NetBoxMatch? Match)> _netBoxFound = new();
    private CancellationTokenSource? _netBoxLookup;
    private CancellationTokenSource? _netBoxSyncLoop;

    public NetBoxConfig NetBoxCfg => _integrations?.NetBox ?? NoNetBox;

    /// <summary>Opens NetBox settings; true when saved.</summary>
    public Func<bool>? NetBoxSettingsDialog { get; set; }

    /// <summary>NetBox is set up and its token can be read here: Open in NetBox shows on entries.</summary>
    [ObservableProperty] private bool _netBoxActive;

    /// <summary>Applies the current settings. Called on open, after the settings change and when the data source closes.</summary>
    public void StartNetBox()
    {
        StopNetBox();
        NetBoxActive = NetBoxCfg.IsConfigured && _integrations?.NetBoxToken is not null;
        if (NetBoxActive && NetBoxCfg.CanSyncProxmox && NetBoxCfg.SyncEnabled && _integrations is { } ints && _store is { } store && _protector is { } protector)
        {
            var cts = _netBoxSyncLoop = new CancellationTokenSource();
            _ = NetBoxSyncLoopAsync(new NetBoxSyncService(ints, store, protector), cts.Token);
        }
        RefreshOverview();
    }

    /// <summary>
    /// Every open RemoteMan checks once a minute whether the Proxmox sync is due; the shared lease makes sure only one
    /// of them runs it every 15 minutes. Results show in NetBox settings.
    /// </summary>
    private static async Task NetBoxSyncLoopAsync(NetBoxSyncService sync, CancellationToken ct)
    {
        try
        {
            // Spread the clients out so they don't all try at the same second after a restart.
            await Task.Delay(TimeSpan.FromSeconds(20 + Random.Shared.Next(60)), ct);
            while (!ct.IsCancellationRequested)
            {
                try { await sync.TickAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* the data source was away: try next minute */ }
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void StopNetBox()
    {
        _netBoxLookup?.Cancel();
        _netBoxLookup = null;
        _netBoxSyncLoop?.Cancel();
        _netBoxSyncLoop = null;
        _netBox?.Dispose();
        _netBox = null;
        _netBoxClientStamp = null;
        _netBoxFound.Clear();
    }

    [RelayCommand]
    private void NetBoxSettings()
    {
        if (NetBoxSettingsDialog?.Invoke() == true) StartNetBox();
    }

    /// <summary>The client for the current settings, made on first use (the jump host tunnel opens then).</summary>
    private async Task<NetBoxClient> NetBoxClientAsync(CancellationToken ct)
    {
        var stamp = _integrations?.NetBoxStamp;
        if (_netBox is not null && _netBoxClientStamp == stamp) return _netBox;
        _netBox?.Dispose();
        _netBox = null;
        var token = _integrations?.NetBoxToken ?? throw new NetBoxApiException("NetBox isn't set up. Open Integrations, NetBox settings.");
        _netBox = await NetBoxConnector.ConnectAsync(NetBoxCfg, token, _store, _protector, ct);
        _netBoxClientStamp = stamp;
        return _netBox;
    }

    private static string NetBoxKey(Entry e) =>
        $"{e.Revision}|{e.Name}|{e.NetBoxObject}|{string.Join(",", e.Endpoints.Select(p => p.Host))}|{e.Web?.Url}";

    /// <summary>The NetBox object for an entry, from the last couple of minutes or asked again.</summary>
    private async Task<NetBoxMatch?> FindInNetBoxAsync(Entry e, CancellationToken ct)
    {
        var key = NetBoxKey(e);
        if (_netBoxFound.TryGetValue(e.Id, out var seen) && seen.Key == key && DateTime.UtcNow - seen.At < NetBoxRemember)
            return seen.Match;
        try
        {
            var client = await NetBoxClientAsync(ct);
            var match = await NetBoxLocator.FindAsync(_store?.Effective(e) ?? e, client, ct, _integrations?.NetBoxSync?.GuestIds);
            _netBoxFound[e.Id] = (key, DateTime.UtcNow, match);
            return match;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A broken tunnel or a changed address: start over with a fresh client next time.
            _netBox?.Dispose();
            _netBox = null;
            throw;
        }
    }

    /// <summary>Overview header: show the button for connectable entries, enabled once the entry is found in NetBox.</summary>
    private void FillNetBox(OverviewViewModel o, Entry e)
    {
        o.ShowNetBox = NetBoxActive && e.IsConnectable;
        if (!o.ShowNetBox) return;
        if (_netBoxFound.TryGetValue(e.Id, out var seen) && seen.Key == NetBoxKey(e) && DateTime.UtcNow - seen.At < NetBoxRemember)
        {
            ShowNetBoxState(o, seen.Match, null);
            return;
        }
        o.NetBoxFound = false;
        o.NetBoxTip = "Looking for it in NetBox…";
        _ = LookUpForOverviewAsync(e);
    }

    private async Task LookUpForOverviewAsync(Entry e)
    {
        _netBoxLookup?.Cancel();
        var cts = _netBoxLookup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        NetBoxMatch? match = null;
        string? error = null;
        try { match = await FindInNetBoxAsync(e, cts.Token); }
        catch (OperationCanceledException) when (_netBoxLookup != cts) { return; }   // the selection moved on
        catch (OperationCanceledException) { error = "NetBox didn't answer in time."; }
        catch (Exception ex) { error = ex.Message; }
        OnUi(() =>
        {
            if (Overview is { } o && o.Node?.Id == e.Id && o.ShowNetBox) ShowNetBoxState(o, match, error);
        });
    }

    private static void ShowNetBoxState(OverviewViewModel o, NetBoxMatch? match, string? error)
    {
        o.NetBoxFound = match is not null;
        o.NetBoxTip = error is not null ? $"Couldn't ask NetBox: {error}"
            : match is null ? "Not in NetBox yet."
            : $"Open {match.Object.Name} in NetBox. Found by: {match.Reason}.";
    }

    /// <summary>Opens the selected entry's device or VM in NetBox, in a RemoteMan web tab.</summary>
    [RelayCommand]
    private async Task OpenInNetBoxAsync()
    {
        if (!NetBoxActive || Selected?.Entry is not { IsConnectable: true } e) return;
        NetBoxMatch? match;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            match = await FindInNetBoxAsync(e, cts.Token);
        }
        catch (OperationCanceledException) { Message = "NetBox didn't answer in time"; return; }
        catch (Exception ex) { Message = $"NetBox: {ex.Message}"; return; }
        if (match is null) { Message = $"{e.Name} isn't in NetBox yet"; return; }

        var cfg = NetBoxCfg;
        var page = new Entry
        {
            Kind = EntryKind.Web,
            Name = $"NetBox · {match.Object.Name}",
            Web = new WebSettings
            {
                Url = NetBoxClient.WebUrl(cfg.Url, match.Object.Kind, match.Object.Id),
                IgnoreCertificateErrors = cfg.IgnoreCertificateErrors,
                AutoFill = false,
                AutoSubmit = false,
            },
        };
        await ConnectEntryAsync(page);
    }
}
