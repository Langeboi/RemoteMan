using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using RemoteMan.App.Services;
using RemoteMan.App.Updates;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Storage;
using RemoteMan.Desktop.Platform;
using RemoteMan.Desktop.Views.Settings;

namespace RemoteMan.Desktop.Views;

/// <summary>The ☰ menu (as More on Windows), the data source switcher and the settings windows it opens.</summary>
public partial class MainWindow
{
    private DispatcherTimer? _accountTimer;

    /// <summary>Import source ("rdm", "rdp" or "putty") the first-run setup asked for, opened once the entries have loaded.</summary>
    public string? ImportAfterLoad { get; set; }
    private readonly UpdatePrefs _updatePrefs = UpdatePrefs.Load();

    /// <summary>A menu item whose action runs after the menu has closed, so a dialog it opens isn't under the menu.</summary>
    private static MenuItem Item(string header, Action click, string? gesture = null)
    {
        var m = new MenuItem { Header = header };
        if (gesture is not null) m.InputGesture = KeyGesture.Parse(gesture);
        m.Click += (_, _) => Dispatcher.UIThread.Post(click, DispatcherPriority.Background);
        return m;
    }

    private static MenuItem Check(string header, bool on, Action click, string? tip = null)
    {
        var m = new MenuItem { Header = header, ToggleType = MenuItemToggleType.CheckBox, IsChecked = on };
        if (tip is not null) ToolTip.SetTip(m, tip);
        m.Click += (_, _) => click();
        return m;
    }

    private void OnMoreMenu(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        menu.Items.Add(Item("Duplicate…", () => _vm.DuplicateCommand.Execute(null), "Ctrl+D"));
        menu.Items.Add(Item("Delete", () => _vm.DeleteCommand.Execute(null), "Delete"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Copy user name", () => _vm.CopyUserNameCommand.Execute(null), "Ctrl+Shift+U"));
        menu.Items.Add(Item("Copy password", () => _vm.CopyPasswordCommand.Execute(null), "Ctrl+Shift+P"));
        menu.Items.Add(Item("Copy both (paste twice)", () => _vm.CopyBothCommand.Execute(null), "Ctrl+Shift+B"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Close tab", () => _vm.CloseSessionCommand.Execute(_vm.ActiveSession), "Ctrl+W"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Templates…", () => _vm.TemplatesDialog?.Invoke()));
        menu.Items.Add(Item("Password generator…", OpenPasswordGenerator, "Ctrl+Shift+G"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Data sources…", OpenDataSources));
        menu.Items.Add(Item(HostedAccount.Instance.IsSignedIn ? $"RemoteMan account ({HostedAccount.Instance.Account})…" : "Sign in to RemoteMan…", () => _ = OpenAccountAsync()));
        menu.Items.Add(Item("Import…", () => OpenImport()));
        menu.Items.Add(Item("Scan network…", () => _vm.NetworkScanDialog?.Invoke(null)));
        menu.Items.Add(Item("Export and backup…", () => Dialogs.RunModal<object?>(new BackupWindow(_vm), this)));
        menu.Items.Add(Item("Restore from backup…", () => Dialogs.RunModal<object?>(new BackupWindow(_vm, section: 2), this)));
        menu.Items.Add(Preferences());
        menu.Items.Add(Integrations());
        menu.Items.Add(Item("Theme…", OpenTheme));
        menu.Items.Add(new Separator());
        menu.Items.Add(Updates());
        menu.Items.Add(Item("What's new", () => _vm.OpenWhatsNew()));
        menu.Items.Add(Item("Release notes", () => OpenUrl(AppInfo.ReleasesUrl)));
        menu.Items.Add(new MenuItem { Header = $"RemoteMan {AppInfo.CurrentVersion}", IsEnabled = false });
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exit", Close));
        if (sender is Control c) menu.ShowAt(c);
    }

    private MenuItem Integrations()
    {
        var m = new MenuItem { Header = "Integrations" };
        m.Items.Add(Item("Zabbix settings…", () => _vm.ZabbixSettingsCommand.Execute(null)));
        if (_vm.ZabbixActive) m.Items.Add(Item("Import from Zabbix…", () => _vm.ImportFromZabbixCommand.Execute(null)));
        m.Items.Add(new Separator());
        m.Items.Add(Item("Oxidized settings…", () => _vm.OxidizedSettingsCommand.Execute(null)));
        m.Items.Add(Item("Oxidized device list…", () => _vm.OxidizedDevicesCommand.Execute(null)));
        m.Items.Add(new Separator());
        m.Items.Add(Item("Gateway settings…", OpenGatewaySettings));
        if (_vm.Chat.IsAvailable)
        {
            m.Items.Add(Item("Chat GIFs (GIPHY)…", OpenGiphySettings));
        }
        return m;
    }

    private MenuItem Preferences()
    {
        var m = new MenuItem { Header = "Preferences" };
        var startup = new MenuItem { Header = "On startup, reopen last sessions" };
        foreach (var (mode, label) in new[] { (ReopenMode.Ask, "Ask"), (ReopenMode.Always, "Always"), (ReopenMode.Never, "Never") })
            startup.Items.Add(Check(label, _vm.ReopenSessions == mode, () => _vm.ReopenSessions = mode));
        m.Items.Add(startup);
        m.Items.Add(Check("Ask before moving entries", _vm.ConfirmMoves, () => _vm.ConfirmMoves = !_vm.ConfirmMoves,
            "Asks \"Move X to Y?\" when you drag entries to another folder or use Move to."));
        var web = new MenuItem { Header = "Websites in web tabs" };
        ToolTip.SetTip(web, "What web tabs ask sites for. Sites with a dark theme of their own (Proxmox, FortiGate, Grafana…) follow it. Entries can choose their own under Advanced > Browser.");
        foreach (var (scheme, label) in new[] { (RemoteMan.Core.Model.WebColorScheme.Dark, "Dark"), (RemoteMan.Core.Model.WebColorScheme.Light, "Light"), (RemoteMan.Core.Model.WebColorScheme.System, "Follow the system") })
            web.Items.Add(Check(label, _vm.WebColorScheme == scheme, () => _vm.WebColorScheme = scheme));
        m.Items.Add(web);
        if (_vm.Chat.IsAvailable)
        {
            var keep = new MenuItem { Header = "Keep chat messages" };
            foreach (var (days, label) in new[] { (0, "Forever"), (365, "1 year"), (90, "90 days") })
                keep.Items.Add(Check(label, _vm.ChatRetentionDays == days, () => _vm.ChatRetentionDays = days,
                    "Older messages are deleted for everyone when RemoteMan starts. The shortest setting on any computer wins."));
            m.Items.Add(keep);
        }
        m.Items.Add(new Separator());
        m.Items.Add(Item("Run setup again…", OpenSetup));
        return m;
    }

    private MenuItem Updates()
    {
        var m = new MenuItem { Header = "Updates" };
        m.Items.Add(Item("Check for updates", () => _ = CheckForUpdatesAsync(userInitiated: true)));
        m.Items.Add(Check("Check for updates automatically", _updatePrefs.AutoCheck, () => { _updatePrefs.AutoCheck = !_updatePrefs.AutoCheck; _updatePrefs.Save(); }));
        var channel = new MenuItem { Header = "Update channel" };
        var test = LinuxUpdates.UsesTestBuilds(_updatePrefs);
        channel.Items.Add(Check("Releases", !test, () => SetChannel("stable")));
        channel.Items.Add(Check("Test builds (newest changes, may have bugs)", test, () => SetChannel("test")));
        m.Items.Add(channel);
        return m;
    }

    private void SetChannel(string channel)
    {
        _updatePrefs.Channel = channel;
        _updatePrefs.Save();
        _ = CheckForUpdatesAsync(userInitiated: true);
    }

    // ---------------- windows ----------------

    private void OpenPasswordGenerator() => Dialogs.RunModal<object?>(new Editor.PasswordGeneratorWindow(this, standalone: true), this);

    private void OpenImport(string? source = null) => Dialogs.RunModal<bool?>(new ImportWindow(_vm, source), this);

    private void OpenDataSources()
    {
        var before = DataSourceKey();
        if (Dialogs.RunModal<bool?>(new DataSourceWindow(_settings), this) != true) return;
        if (DataSourceKey() != before) _ = _vm.ReloadDataSourceAsync();
    }

    private async Task OpenAccountAsync()
    {
        var before = Snapshot();
        await AccountDialog.ShowAsync(this, _settings);
        AfterAccountChange(before, null);
    }

    /// <summary>The Theme window. Terminal highlighting applies right away; the app theme after a restart.</summary>
    public void OpenTheme()
    {
        var w = new ThemeWindow(_vm.Theme, _vm.Shading);
        if (Dialogs.RunModal<bool?>(w, this) != true) return;
        if (w.HighlightChanged) TerminalPrefs.SetHighlight(w.PickedHighlight, w.PickedHighlightOverrides);
        if (w.Picked == AvaloniaThemes.Current.Id && w.PickedShading == AvaloniaThemes.CurrentShading) return;
        _vm.Theme = w.Picked;
        _vm.Shading = w.PickedShading;
        var name = $"{ThemeCatalog.Find(w.Picked).Name} with {w.PickedShading.ToString().ToLowerInvariant()} shading";
        if (Dialogs.Choose("Restart to apply the theme",
                $"{name} is used from the next start. Restart RemoteMan now? Open sessions are closed; you can reopen them when it starts.",
                ["Restart now", "Later"], this) == 0)
            RestartApp();
    }

    private void OpenSetup()
    {
        var before = DataSourceKey();
        var w = new SetupWindow(_settings, rerun: true);
        Dialogs.RunModal<bool?>(w, this);
        if (DataSourceKey() != before || w.IntegrationsChanged) _ = _vm.ReloadDataSourceAsync();
        ReloadAi();
        if (w.ImportAfter is { } source) OpenImport(source);
        if (!w.NeedsRestart) return;
        if (Dialogs.Choose("Restart to apply setup",
                "The new theme is used from the next start. Restart RemoteMan now? Open sessions are closed; you can reopen them when it starts.",
                ["Restart now", "Later"], this) == 0)
            RestartApp();
    }

    /// <summary>Closes this window (which saves the open tabs for reopening) and starts RemoteMan again.</summary>
    private void RestartApp()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) { Close(); return; }
        Closed += (_, _) =>
        {
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                // Run as "dotnet remoteman.dll" (development): start the same way.
                if (Path.GetFileNameWithoutExtension(exe) == "dotnet" && typeof(MainWindow).Assembly.Location is { Length: > 0 } dll) psi.ArgumentList.Add(dll);
                Process.Start(psi);
            }
            catch (Exception ex) { CrashLog.Write(ex, "restart"); }
        };
        Close();
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false }); }
        catch (Exception) { }
    }

    // ---------------- data sources ----------------

    private void OnDataSourcePicker(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Add(DataSourceConfig ds, string label)
        {
            var name = ds.Name;
            menu.Items.Add(Check(label, ds.Name == _settings.Active.Name, () => Dispatcher.UIThread.Post(() => SwitchDataSource(name), DispatcherPriority.Background)));
        }
        foreach (var ds in _settings.DataSources.Where(d => d.Hosted is null)) Add(ds, $"{ds.Name}  ({ds.Kind})");
        var hosted = _settings.DataSources.Where(d => d.Hosted is not null).ToList();
        if (hosted.Count > 0 || HostedAccount.Instance.IsSignedIn)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = $"RemoteMan account · {HostedAccount.Instance.Account ?? "signed out"}", IsEnabled = false });
            foreach (var ds in hosted) Add(ds, $"{ds.Name}  ({ds.Hosted!.AccessLabel})");
            if (hosted.Count == 0) menu.Items.Add(new MenuItem { Header = "No workspaces yet", IsEnabled = false });
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(HostedAccount.Instance.IsSignedIn ? "RemoteMan account…" : "Sign in to RemoteMan…", () => _ = OpenAccountAsync()));
        menu.Items.Add(Item("Manage data sources…", OpenDataSources));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Expand all", () => SetExpanded(true)));
        menu.Items.Add(Item("Collapse all", () => SetExpanded(false)));
        menu.Items.Add(Item("Import…", () => OpenImport()));
        menu.Items.Add(Item("Scan network…", () => _vm.NetworkScanDialog?.Invoke(null)));
        if (sender is Control c) menu.ShowAt(c);
    }

    private void SetExpanded(bool open)
    {
        void Walk(IEnumerable<EntryNode> nodes)
        {
            foreach (var n in nodes) { if (n.IsFolder && (open || !n.IsRoot)) n.IsExpanded = open; Walk(n.Children); }
        }
        Walk(_vm.Roots);
    }

    private void SwitchDataSource(string name)
    {
        if (name == _settings.Active.Name) return;
        if (_settings.DataSources.FirstOrDefault(d => d.Name == name) is { } target && !EnsureVaultPassphrase(target)) return;
        _settings.ActiveDataSource = name;
        _settings.Save();
        _ = _vm.ReloadDataSourceAsync();
    }

    private string DataSourceKey()
    {
        var a = _settings.Active;
        return string.Join("\u0001", a.Name, a.Kind, string.Join("\n", a.ConnectionStrings), a.UseWindowsLogin, a.GatewaySite, a.GatewayAlways,
            a.UseSharedVaultKey, Secrets.LoadVaultPassphrase(a));
    }

    /// <summary>A shared data source needs its vault passphrase once on this computer.</summary>
    private bool EnsureVaultPassphrase(DataSourceConfig cfg)
    {
        if (cfg.Kind == DataSourceKind.Sqlite && !cfg.UseSharedVaultKey) return true;
        if (Secrets.LoadVaultPassphrase(cfg) is not null) return true;
        var box = new TextBox { PasswordChar = '●', Width = 360 };
        box.AttachedToVisualTree += (_, _) => box.Focus();
        var text = cfg.Hosted is not null
            ? $"Saved passwords in {cfg.Name} are encrypted with a passphrase everyone in it shares. Ask whoever runs the workspace for it. " +
              "If you're the first one in, choose one now and tell the others. RemoteMan keeps it on this computer only."
            : $"{cfg.Name} encrypts saved passwords with a passphrase everyone on it shares. Type it once; RemoteMan keeps it on this computer.";
        if (Dialogs.Choose($"Vault passphrase for {cfg.Name}", text, ["Open", "Cancel"], this, box) != 0 || string.IsNullOrEmpty(box.Text)) return false;
        Secrets.SaveVaultPassphrase(cfg, box.Text);
        return true;
    }

    // ---------------- RemoteMan account ----------------

    /// <summary>Signed in: the account's workspace list is checked at start and every minute, and the data sources follow.</summary>
    private void SetUpHostedAccount()
    {
        _accountTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _accountTimer.Tick += async (_, _) => await SyncAccountAsync();
        Opened += async (_, _) => { _accountTimer.Start(); await SyncAccountAsync(); };
        Closed += (_, _) => _accountTimer.Stop();
    }

    private async Task SyncAccountAsync()
    {
        if (!HostedAccount.Instance.IsSignedIn) return;
        var before = Snapshot();
        var r = await HostedAccount.Instance.SyncAsync(_settings);
        AfterAccountChange(before, r);
    }

    private (DataSourceConfig Active, string Key) Snapshot() =>
        (_settings.Active, string.Join("\n", _settings.Active.ConnectionStrings) + "\u0001" + _settings.Active.RuntimePassword);

    private void AfterAccountChange((DataSourceConfig Active, string Key) before, HostedAccount.SyncResult? r)
    {
        if (r is not null && AccountDialog.Describe(r) is { } what) _vm.Message = what;
        if (!_settings.DataSources.Contains(before.Active))
        {
            Dialogs.Info($"{before.Active.Name} is closed",
                (r?.SignedOut == true ? "You were signed out of your RemoteMan account" : $"You're no longer a member of {before.Active.Name}") +
                $", so it was closed and this computer's copy deleted. RemoteMan opened {_settings.Active.Name} instead.", this);
            _ = _vm.ReloadDataSourceAsync();
        }
        else if (Snapshot().Key != before.Key) _ = _vm.ReloadDataSourceAsync();
    }

    // ---------------- updates ----------------

    /// <summary>At start (once a day at most) and from ☰ > Updates: a newer package on the channel is offered for download and install.</summary>
    private async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (!userInitiated && (!_updatePrefs.AutoCheck || _updatePrefs.LastCheck is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromHours(20))) return;
        LinuxUpdates.Release? latest;
        try { latest = await LinuxUpdates.LatestAsync(LinuxUpdates.UsesTestBuilds(_updatePrefs)); }
        catch (Exception ex)
        {
            if (userInitiated) Dialogs.Error("Couldn't check for updates", ex.Message, this);
            return;
        }
        _updatePrefs.LastCheck = DateTimeOffset.UtcNow;
        _updatePrefs.Save();
        var current = AppInfo.CurrentVersion;
        if (latest is null || !LinuxUpdates.IsNewer(latest.Version, current))
        {
            if (userInitiated) Dialogs.Info("RemoteMan is up to date", $"You have {current}, the newest on the {(LinuxUpdates.UsesTestBuilds(_updatePrefs) ? "test build" : "release")} channel.", this);
            return;
        }
        if (!userInitiated && _updatePrefs.SkippedVersion == latest.Version) return;
        var kind = LinuxUpdates.Installed();
        var package = LinuxUpdates.PackageFor(latest, kind);
        if (package is null)
        {
            if (Dialogs.Choose($"RemoteMan {latest.Version} is out", $"You have {current}. RemoteMan here wasn't installed from a .deb or Arch package, so download the new tar.gz from the release page.",
                    ["Open the release page", "Later"], this) == 0)
                OpenUrl(latest.PageUrl);
            return;
        }
        var choice = Dialogs.Choose($"RemoteMan {latest.Version} is out", $"You have {current}. Download and install it now? Your system asks for your password to install it.",
            ["Install", "Release notes", userInitiated ? "Later" : "Skip this version"], this);
        if (choice == 1) { OpenUrl(latest.PageUrl); return; }
        if (choice != 0)
        {
            if (!userInitiated && choice == 2) { _updatePrefs.SkippedVersion = latest.Version; _updatePrefs.Save(); }
            return;
        }
        string file;
        try
        {
            _vm.Message = $"Downloading RemoteMan {latest.Version}…";
            file = await LinuxUpdates.DownloadAsync(package.Value, new Progress<double>(p => _vm.Message = $"Downloading RemoteMan {latest.Version}… {p:0}%"));
        }
        catch (Exception ex) { _vm.Message = ""; Dialogs.Error("The download failed", ex.Message, this); return; }
        _vm.Message = $"Installing RemoteMan {latest.Version}…";
        var (ok, output) = await LinuxUpdates.InstallAsync(kind, file);
        _vm.Message = "";
        if (!ok)
        {
            var cmd = LinuxUpdates.InstallCommand(kind, file);
            var copy = Dialogs.Choose("Install it from a terminal", $"The package is downloaded. Run this to install it:\n\n{cmd}" + (output.Length > 0 ? $"\n\n{output}" : ""),
                ["Copy command", "Close"], this);
            if (copy == 0 && Clipboard is { } cb) await cb.SetTextAsync(cmd);
            return;
        }
        if (Dialogs.Choose($"RemoteMan {latest.Version} is installed", "Restart RemoteMan now to use it? Open sessions are closed; you can reopen them when it starts.", ["Restart now", "Later"], this) == 0)
            RestartApp();
    }
}
