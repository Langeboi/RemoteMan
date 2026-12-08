using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteMan.App.Services;
using RemoteMan.Core.Integrations.Oxidized;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Core.Networking;
using RemoteMan.Protocols;

namespace RemoteMan.App.ViewModels;

/// <summary>Oxidized: last backup on the entry card, a mark on entries whose backups fail, and the Config backups tab.</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _oxCts;
    private OxidizedSnapshot? _oxSnapshot;

    // --- dialogs supplied by the window ---
    /// <summary>Pick an Oxidized node for an entry. Returns the node's full name, "" to unlink, or null when cancelled.</summary>
    public Func<OxidizedSnapshot, Entry, string?>? OxidizedLinkDialog { get; set; }
    /// <summary>Opens Oxidized settings; true when saved.</summary>
    public Func<bool>? OxidizedSettingsDialog { get; set; }

    public OxidizedSnapshot? OxidizedSnapshot => _oxSnapshot;

    [ObservableProperty] private bool _oxidizedActive;
    [ObservableProperty] private string _oxidizedStatusText = "";

    [ObservableProperty] private bool _selectedOxidizedVisible;
    [ObservableProperty] private bool _selectedOxidizedLinked;
    /// <summary>ok, stale, fail or never: the backup glyph's colour on the overview chip.</summary>
    [ObservableProperty] private string _selectedOxidizedState = "never";
    [ObservableProperty] private string _selectedOxidizedText = "";
    [ObservableProperty] private string _selectedOxidizedTip = "";

    public bool SelectedOxidizedUnlinked => SelectedOxidizedVisible && !SelectedOxidizedLinked;
    partial void OnSelectedOxidizedVisibleChanged(bool value) => OnPropertyChanged(nameof(SelectedOxidizedUnlinked));
    partial void OnSelectedOxidizedLinkedChanged(bool value) => OnPropertyChanged(nameof(SelectedOxidizedUnlinked));

    /// <summary>A connected client with the current settings. The caller disposes it.</summary>
    public Task<OxidizedClient> ConnectOxidizedAsync(CancellationToken ct = default)
    {
        var cfg = OxidizedCfg;
        return OxidizedConnector.ConnectAsync(cfg, _integrations?.OxidizedPassword, _store, _protector, ct);
    }

    /// <summary>(Re)starts the node list refresh with the current settings. Called on open and after the settings change.</summary>
    public Task StartOxidizedAsync()
    {
        StopOxidized();
        var cfg = OxidizedCfg;
        _oxSnapshot = null;
        OxidizedActive = cfg.IsConfigured;
        OxidizedStatusText = OxidizedActive ? "Oxidized: connecting…" : "";
        ApplyOxidized();
        _ = RunOxidizedFeedSyncAsync();
        if (!OxidizedActive) return Task.CompletedTask;

        var cts = _oxCts = new CancellationTokenSource();
        var interval = TimeSpan.FromMinutes(Math.Clamp(cfg.PollMinutes, 1, 120));
        // In the background, so a slow or unreachable Oxidized never holds up opening the app.
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                await RefreshOxidizedAsync(cts.Token);
                while (await timer.WaitForNextTickAsync(cts.Token)) await RefreshOxidizedAsync(cts.Token);
            }
            catch (OperationCanceledException) { }
        });
        return Task.CompletedTask;
    }

    private void StopOxidized()
    {
        _oxCts?.Cancel();
        _oxCts?.Dispose();
        _oxCts = null;
    }

    /// <summary>Fetches the node list now (also after Back up now in a backups tab).</summary>
    public async Task RefreshOxidizedAsync(CancellationToken ct = default)
    {
        var cfg = OxidizedCfg;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(60));
            using var client = await ConnectOxidizedAsync(linked.Token);
            var nodes = await client.GetNodesAsync(linked.Token);
            var snap = new OxidizedSnapshot(nodes, cfg.MatchOptions, DateTimeOffset.UtcNow);
            OnUi(() =>
            {
                if (ct.IsCancellationRequested) return;
                _oxSnapshot = snap;
                var failing = snap.FailingCount;
                OxidizedStatusText = $"Oxidized: {nodes.Count} device{(nodes.Count == 1 ? "" : "s")}" +
                    (failing > 0 ? $", {failing} failing" : ", all backed up") + $" · {snap.FetchedAt.ToLocalTime():HH:mm}";
                ApplyOxidized();
                _ = RunOxidizedFeedSyncAsync();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                if (ct.IsCancellationRequested) return;
                OxidizedStatusText = _oxSnapshot is { } last
                    ? $"Oxidized: {ex.Message} (showing data from {last.FetchedAt.ToLocalTime():HH:mm})"
                    : $"Oxidized: {ex.Message}";
                RefreshOxidizedCard();
                RefreshDashboard();
            });
        }
    }

    /// <summary>Marks entries whose last backup failed, and refreshes the card.</summary>
    private void ApplyOxidized()
    {
        var snap = _oxSnapshot;
        var now = DateTimeOffset.UtcNow;
        foreach (var n in _nodes.Values)
        {
            if (n.IsFolder || snap is null || !n.Entry.IsConnectable) { n.BackupState = null; n.BackupTip = null; continue; }
            var node = snap.Matcher.Match(n.Entry)?.Node;
            var state = node?.StateAt(now);
            n.BackupState = state is "fail" or "stale" ? state : null;
            n.BackupTip = node is null ? null : state switch
            {
                "fail" => $"Config backup: last run {node.StatusText}" + (node.LastRun is { } t ? $" ({t.ToLocalTime():d MMM HH:mm})" : ""),
                "stale" => $"Config backup: none since {node.LastRun!.Value.ToLocalTime():d MMM HH:mm} ({OxidizedSnapshot.Age(node.LastRun.Value, now)})",
                _ => null,
            };
        }
        RefreshOxidizedCard();
        RefreshDashboard();
    }

    private void RefreshOxidizedCard()
    {
        try { RefreshOxidizedCardCore(); }
        finally { if (!_refreshingProperties) RefreshOverview(); }
    }

    private void RefreshOxidizedCardCore()
    {
        var e = Selected?.Entry;
        SelectedOxidizedVisible = OxidizedActive && e is { IsConnectable: true } && _oxSnapshot is not null;
        if (!SelectedOxidizedVisible || e is null || _oxSnapshot is not { } snap)
        {
            SelectedOxidizedLinked = false;
            return;
        }
        var m = snap.Matcher.Match(e);
        SelectedOxidizedLinked = m is not null;
        if (m is null) { SelectedOxidizedText = ""; SelectedOxidizedTip = ""; return; }
        var node = m.Node;
        var now = DateTimeOffset.UtcNow;
        SelectedOxidizedState = node.StateAt(now);
        SelectedOxidizedText = node.IsOk
            ? (node.LastRun is { } t ? $"Backed up {OxidizedSnapshot.Age(t, now)}" : "Backed up")
            : node.IsFailing ? $"Last backup {node.StatusText}" + (node.LastRun is { } f ? $", {OxidizedSnapshot.Age(f, now)}" : "")
            : "Not backed up yet";
        SelectedOxidizedTip = $"{node.FullName} ({node.Model}, {node.Ip}). {m.Reason}" +
            (node.LastChanged is { } c ? $". Config last changed {c.ToLocalTime():d MMM yyyy HH:mm}" : "");
    }

    // ---------------- commands ----------------

    /// <summary>Opens (or switches to) the Config backups tab for the selected entry.</summary>
    [RelayCommand]
    private async Task OpenConfigBackupsAsync()
    {
        if (Selected?.Entry is not { IsConnectable: true } e) return;
        if (!OxidizedActive) { Message = "Set up Oxidized first (More, Oxidized settings)"; return; }
        if (_oxSnapshot is null) await RefreshOxidizedAsync(_oxCts?.Token ?? default);
        if (_oxSnapshot is not { } snap) { Message = OxidizedStatusText.Length > 0 ? OxidizedStatusText : "Oxidized hasn't answered yet"; return; }

        var existing = Sessions.OfType<ConfigBackupsSessionViewModel>().FirstOrDefault(s => s.Entry.Id == e.Id);
        if (existing is not null) { ActiveSession = existing; return; }

        var m = snap.Matcher.Match(e);
        if (m is null)
        {
            if (Choose?.Invoke("No Oxidized device for this entry", $"Oxidized has no device that matches {e.Name} by address or name. Pick it from the list?",
                    ["Pick device…", "Cancel"]) != 0) return;
            await LinkToOxidizedAsync();
            if (_store?.Get(e.Id) is { } updated) e = updated;
            m = _oxSnapshot?.Matcher.Match(e);
            if (m is null) return;
        }
        var s = new ConfigBackupsSessionViewModel(e, m.Node, OxidizedCfg.Url, ConnectOxidizedAsync, () => RefreshOxidizedAsync(_oxCts?.Token ?? default))
        {
            OpenPage = url => _ = OpenOxidizedPageAsync(url),
        };
        TrackFailures(s);
        AddSession(s);
        Message = "";
    }

    [RelayCommand]
    private async Task OpenInOxidizedAsync()
    {
        if (_oxSnapshot is not { } snap || Selected?.Entry is not { } e || snap.Matcher.Match(e) is not { } m) return;
        await OpenOxidizedPageAsync(OxidizedClient.NodePageUrl(OxidizedCfg.Url, m.Node));
    }

    private bool _downloadingConfigs;

    /// <summary>Dashboard / More: every device's latest config from Oxidized in one zip.</summary>
    [RelayCommand]
    private Task DownloadAllConfigsAsync() => DownloadConfigsAsync(null, "oxidized-configs");

    /// <summary>Folder menu: the latest config of each device in the folder (and its subfolders) that matches an Oxidized device.</summary>
    public Task DownloadFolderConfigsAsync(Entry folder)
    {
        if (_oxSnapshot is not { } snap || _store is null) return DownloadConfigsAsync(null, "oxidized-configs");
        var inside = _store.Entries.Where(e => e.IsConnectable && IsInsideFolder(e, folder.Id)).ToList();
        var nodes = inside.Select(e => snap.Matcher.Match(_store.Effective(e))?.Node).OfType<OxidizedNode>()
            .DistinctBy(n => n.FullName, StringComparer.OrdinalIgnoreCase).ToList();
        if (nodes.Count == 0) { Message = $"No device in {folder.Name} matches an Oxidized device"; return Task.CompletedTask; }
        return DownloadConfigsAsync(nodes, $"{OxidizedArchive.SafeName(folder.Name)}-configs");
    }

    private bool IsInsideFolder(Entry e, Guid folderId)
    {
        var at = e;
        for (var hops = 0; hops < 64 && at.ParentId is { } pid; hops++)
        {
            if (pid == folderId) return true;
            if (_store?.Get(pid) is not { } parent) return false;
            at = parent;
        }
        return false;
    }

    /// <summary>
    /// Asks where to save, then fetches each device's latest config through the same connection as the rest of the
    /// Oxidized integration (directly, the jump host or the gateway) and writes them to one zip. Written to a
    /// temporary file first, so a cancelled or failed download never leaves half a zip behind.
    /// </summary>
    private async Task DownloadConfigsAsync(IReadOnlyList<OxidizedNode>? nodes, string fileStem)
    {
        if (_downloadingConfigs) { Message = "Already downloading configs…"; return; }
        if (!OxidizedActive) { Message = "Set up Oxidized first (More, Oxidized settings)"; return; }
        if (nodes is null && _oxSnapshot is null)
        {
            Message = "Asking Oxidized for its devices…";
            await RefreshOxidizedAsync(_oxCts?.Token ?? default);
        }
        nodes ??= _oxSnapshot?.Nodes.OrderBy(n => n.FullName, StringComparer.OrdinalIgnoreCase).ToList();
        if (nodes is null) { Message = OxidizedStatusText; return; }
        if (nodes.Count == 0) { Message = "Oxidized has no devices to download"; return; }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"Save {nodes.Count} config backup{(nodes.Count == 1 ? "" : "s")}",
            FileName = $"{fileStem}-{DateTime.Now:yyyy-MM-dd}.zip",
            Filter = "Zip archive|*.zip",
            DefaultExt = ".zip",
        };
        if (dlg.ShowDialog(System.Windows.Application.Current?.MainWindow) != true) return;
        var path = dlg.FileName;
        var temp = path + ".part";

        _downloadingConfigs = true;
        var total = nodes.Count;
        var progress = new Progress<int>(n => Message = $"Downloading configs from Oxidized… {n} of {total}");
        Message = $"Downloading configs from Oxidized… 0 of {total}";
        try
        {
            using var client = await ConnectOxidizedAsync();
            OxidizedArchiveResult result;
            await using (var file = new System.IO.FileStream(temp, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None))
                result = await OxidizedArchive.WriteAsync(file, nodes, (n, ct) => client.GetLatestAsync(n, ct), progress);
            System.IO.File.Move(temp, path, overwrite: true);
            var name = System.IO.Path.GetFileName(path);
            Message = result.Failed.Count == 0
                ? $"Saved {result.Saved} config{(result.Saved == 1 ? "" : "s")} to {name}"
                : $"Saved {result.Saved} config{(result.Saved == 1 ? "" : "s")} to {name}; {result.Failed.Count} had none (listed in MISSING.txt)";
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
            catch (Exception) { /* the message says where it went */ }
        }
        catch (Exception ex)
        {
            try { System.IO.File.Delete(temp); } catch (Exception) { }
            Message = $"Download of configs failed: {ex.Message}";
        }
        finally { _downloadingConfigs = false; }
    }

    /// <summary>
    /// Opens a page of the Oxidized web UI. On the local network (Oxidized answers directly) it opens in the
    /// default browser as before. When it doesn't answer and a gateway is set up, it opens in a built-in browser
    /// tab that goes through the gateway site's web proxy, the same way web entries on a gateway site do. Off-site
    /// already known (or the switch says Connected): the direct try is skipped. A jump host in Oxidized settings
    /// or no gateway: the default browser, as before.
    /// </summary>
    public async Task OpenOxidizedPageAsync(string url)
    {
        var cfg = OxidizedCfg;
        var gw = GatewayService.Instance;
        var site = cfg.JumpHostEntryId is null && gw.Mode != GatewayMode.Disconnected ? gw.DefaultSite(_settings.Active) : null;
        Uri? baseUri = null;
        try { baseUri = OxidizedClient.BaseUri(cfg.Url); } catch (Exception) { }
        if (site is not null && baseUri is not null)
        {
            var target = new HostEndpoint(baseUri.Host, baseUri.Port);
            var direct = false;
            if (!gw.PreferGateway(site))
            {
                Message = "Opening Oxidized…";
                var probe = new Entry { Kind = EntryKind.Web, Name = "Oxidized", Endpoints = [target] };
                var resolver = new EndpointResolver { Timeout = TimeSpan.FromMilliseconds(Math.Max(_settings.FallbackTimeoutMs, 500)) };
                direct = (await resolver.ResolveAsync(probe)).Success;
                if (direct) gw.RecordPath(site, direct: true);
            }
            if (!direct && gw.WebProxy(site) is { } proxy)
            {
                OpenOxidizedTab(url, target, proxy.Port, site);
                return;
            }
        }
        Message = "";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Message = ex.Message; }
    }

    /// <summary>A built-in browser tab on an Oxidized page through the gateway site's web proxy (an ad-hoc web entry, not saved).</summary>
    private void OpenOxidizedTab(string url, HostEndpoint target, int proxyPort, string site)
    {
        var cfg = OxidizedCfg;
        var e = new Entry
        {
            Kind = EntryKind.Web,
            Name = "Oxidized",
            Endpoints = [target],
            Web = new WebSettings
            {
                Url = url,
                IgnoreCertificateErrors = cfg.IgnoreCertificateErrors,
                AutoFill = false,
                AutoSubmit = false,
                AnswerBasicAuth = true,
            },
        };
        var user = string.IsNullOrWhiteSpace(cfg.UserName) ? null : cfg.UserName.Trim();
        var cred = user is null ? ResolvedCredential.None : new ResolvedCredential(user, null, _integrations?.OxidizedPassword, null, null);
        var s = new WebSessionViewModel(e, target, cred, false) { Via = $"{target} via gateway {site}", ProxyPort = proxyPort, GatewaySite = site };
        s.CloseRequested += (_, _) => CloseSession(s);
        TrackFailures(s);
        AddSession(s);
        Message = $"Oxidized: not reachable directly, opened through gateway {site}";
    }

    [RelayCommand]
    private async Task LinkToOxidizedAsync()
    {
        if (_store is null || Selected?.Entry is not { IsConnectable: true } e) return;
        if (_oxSnapshot is not { } snap) { Message = OxidizedActive ? "Oxidized hasn't answered yet" : "Set up Oxidized first (More, Oxidized settings)"; return; }
        if (OxidizedLinkDialog?.Invoke(snap, e) is not { } node) return;
        if (!_store.IsOnline) { Message = "Offline: the link can be saved once the database is back"; return; }
        var copy = EntryStore.Clone(e);
        copy.OxidizedNode = node.Length == 0 ? null : node;
        try
        {
            await _store.SaveAsync(copy);
            Message = node.Length == 0 ? $"{e.Name} unlinked from Oxidized" : $"{e.Name} linked to Oxidized device {node}";
        }
        catch (Exception ex) { Message = ex.Message; }
    }

    [RelayCommand]
    private async Task OxidizedSettingsAsync()
    {
        if (OxidizedSettingsDialog?.Invoke() == true) await StartOxidizedAsync();
    }
}
