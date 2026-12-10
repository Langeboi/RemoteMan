using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;

namespace RemoteMan.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppSettings _settings;
    private bool _closing;

    public MainWindow() : this(new AppSettings()) { }

    public MainWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        Dialogs.Owner = this;
        DataContext = _vm = new MainViewModel(settings)
        {
            PromptPassword = title => Dialogs.PromptPassword(title, this),
            Choose = (title, text, buttons) => Dialogs.Choose(title, text, buttons, this),
            Confirm = (title, text, action) => Dialogs.Confirm(title, text, action, this),
        };
        _vm.EditDialog = (entry, store, protector) =>
        {
            var w = new Views.Editor.EntryEditorWindow(entry, store, protector)
            {
                Zabbix = _vm.ZabbixSnapshot,
                TemplateHeading = _vm.EditingFromTemplate is { } t
                    ? $"New {RemoteMan.App.Views.IconCatalog.KindName(EntryNode.KindTagFor(entry.Kind))} entry from template {t.Name}"
                      + (t.Template?.CompanionKind is { } ck ? $" (also makes a {ck} entry)" : "")
                    : null,
            };
            if (Dialogs.RunModal<bool?>(w, this) != true) return null;
            // A login typed in the entry and kept as a reusable credential is saved first.
            return w.NewCredential is { } cred ? [cred, entry] : [entry];
        };
        _vm.TemplatesDialog = () => Dialogs.RunModal<object?>(new Views.Editor.TemplatesWindow(_vm), this);
        _vm.SaveAsTemplateDialog = entry => Dialogs.RunModal<object?>(
            new Views.Editor.TemplatesWindow(_vm, RemoteMan.Core.Model.EntryTemplates.FromEntry(entry, entry.Name + " template")), this);
        _vm.ZabbixLinkDialog = (snap, entry) =>
        {
            var dlg = new Views.Editor.ZabbixLinkWindow(snap, entry);
            return Dialogs.RunModal<bool?>(dlg, this) == true ? dlg.ChosenHostId ?? "" : null;
        };
        _vm.NetworkScanDialog = folder => Dialogs.RunModal<bool?>(new Views.Integrations.NetworkScanWindow(_vm, _settings, folder), this);
        _vm.ZabbixImportDialog = (snap, store) =>
        {
            var dlg = new Views.Integrations.ZabbixImportWindow(snap, store, _vm.ZabbixCfg.Url, _vm.ImportParentFolder());
            return Dialogs.RunModal<bool?>(dlg, this) == true ? dlg.Plan : null;
        };
        _vm.ZabbixSettingsDialog = () =>
            Dialogs.RunModal<bool?>(new Views.Integrations.ZabbixSettingsWindow(_vm.Integrations, _vm.Store, _vm.Protector), this) == true;
        _vm.OxidizedLinkDialog = (snap, entry) =>
        {
            var dlg = new Views.Integrations.OxidizedLinkWindow(snap, entry);
            return Dialogs.RunModal<bool?>(dlg, this) == true ? dlg.ChosenNode ?? "" : null;
        };
        _vm.OxidizedSettingsDialog = () =>
            Dialogs.RunModal<bool?>(new Views.Integrations.OxidizedSettingsWindow(_vm.Integrations, _vm.Store, _vm.Protector), this) == true;
        _vm.OxidizedFeedDialog = () => Dialogs.RunModal<object?>(new Views.Integrations.OxidizedFeedWindow(_vm), this);
        _vm.AskReopen = names =>
        {
            var shown = names.Take(8).Select(n => "  •  " + n).ToList();
            if (names.Count > 8) shown.Add($"  …and {names.Count - 8} more");
            var text = (names.Count == 1 ? "This session was open" : $"These {names.Count} sessions were open") +
                       " when you closed RemoteMan:\n\n" + string.Join("\n", shown);
            var (yes, remember) = Dialogs.AskWithRemember("Reopen last sessions?", text, "Reopen", "Not now", "Don't ask again", this);
            return (yes, remember);
        };
        _vm.AskMove = (title, text) => Dialogs.AskWithRemember(title, text, "Move", "Cancel", "Don't ask again", this);
        // A tab opened "in its own window": until session windows come to this app, it opens as a tab.
        _vm.OpenWindow = s => _vm.Sessions.Add(s);
        _vm.RevealRequested += (_, node) => Dispatcher.UIThread.Post(() => Tree.SelectedItem = node, DispatcherPriority.Loaded);
        _vm.PropertyChanged += OnVmChanged;

        SessionViews.Register(SessionHost.DataTemplates, _vm);
        SetUpChatAndSharing();
        SetUpAi();
        SetUpGateway();
        TitleBar.PointerPressed += OnTitleBarPressed;
        TitleBar.DoubleTapped += (_, _) => ToggleMaximize();
        Search.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _vm.QuickConnectCommand.Execute(null); e.Handled = true; } };
        QuickHost.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _vm.QuickConnectHostCommand.Execute(null); e.Handled = true; } };
        KeyDown += OnWindowKeyDown;

        Opened += async (_, _) =>
        {
            ApplySplit();
            if (_settings.Active.Hosted is not null) EnsureVaultPassphrase(_settings.Active);
            try { await _vm.InitializeAsync(); }
            catch (Exception ex) { CrashLog.Write(ex, "startup"); _vm.Message = ex.Message; }
            // First start after an update: the What's new tab opens by itself.
            if (RemoteMan.App.Updates.WhatsNew.Pending.Count > 0) _vm.OpenWhatsNew();
            // The first-run setup picked an import source: open the import window on it once the entries are loaded.
            if (ImportAfterLoad is { } source) { ImportAfterLoad = null; Dispatcher.UIThread.Post(() => OpenImport(source), DispatcherPriority.Background); }
        };
        Closing += OnClosing;
        SetUpHostedAccount();
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _ = CheckForUpdatesAsync(userInitiated: false), DispatcherPriority.ApplicationIdle);
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing) return;
        // Sessions are frozen and the data source closed before the window goes, like the Windows app.
        e.Cancel = true;
        _closing = true;
        try { _vm.FreezeOpenSessions(); await _vm.DisposeAsync(); }
        catch (Exception ex) { CrashLog.Write(ex, "close"); }
        try { _settings.Save(); } catch (Exception) { }
        Close();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsSplit)) ApplySplit();
    }

    /// <summary>The right pane's columns open (or shut) in both the tab strip grid and the session grid.</summary>
    private void ApplySplit()
    {
        void Set(Grid? g)
        {
            if (g is null || g.ColumnDefinitions.Count < 3) return;
            g.ColumnDefinitions[1].Width = new GridLength(_vm.IsSplit ? 4 : 0);
            g.ColumnDefinitions[2].Width = _vm.IsSplit ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        }
        Set(Panes);
        Set(SessionHost.ItemsPanelRoot as Grid);
    }

    // ---------------- title bar ----------------

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (e.Source is TextBox || (e.Source as Visual)?.FindAncestorOfType<TextBox>() is not null) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1) BeginMoveDrag(e);
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && e.KeyModifiers == KeyModifiers.Control) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.G && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)) { e.Handled = true; Dispatcher.UIThread.Post(OpenPasswordGenerator); }
        else if (!e.Handled && OnChatShortcut(e)) e.Handled = true;
    }

    // ---------------- tree ----------------

    private void OnTreeSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        _vm.Selected = Tree.SelectedItem is EntryNode { IsRoot: false } n ? n : null;

    /// <summary>A click on the selected entry opens its preview tab (the arrow that folds a folder doesn't).</summary>
    private void OnTreeTapped(object? sender, TappedEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Source is not Visual v) return;
        if (v.FindAncestorOfType<ToggleButton>(includeSelf: true) is not null) return;
        if (v.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext is EntryNode n && n == _vm.Selected) _vm.ShowOverview();
    }

    private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext is not EntryNode n) return;
        if (n.Entry.IsConnectable) { _vm.ConnectCommand.Execute(n); e.Handled = true; }
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Tree.SelectedItem is not EntryNode n) return;
        if (n.Entry.IsConnectable) _vm.ConnectCommand.Execute(n); else n.IsExpanded = !n.IsExpanded;
        e.Handled = true;
    }

    /// <summary>Right-clicking a row acts on that row: it's selected first.</summary>
    private EntryNode? MenuNode(object? sender)
    {
        if ((sender as Control)?.DataContext is not EntryNode n) return null;
        Tree.SelectedItem = n;
        _vm.Selected = n.IsRoot ? null : n;
        return n;
    }

    private void OnMenuConnect(object? sender, RoutedEventArgs e) { if (MenuNode(sender) is { } n) _vm.ConnectCommand.Execute(n); }
    private void OnMenuEdit(object? sender, RoutedEventArgs e) { if (MenuNode(sender) is not null) Dispatcher.UIThread.Post(() => _vm.EditCommand.Execute(null), DispatcherPriority.Background); }
    private void OnMenuDuplicate(object? sender, RoutedEventArgs e) { if (MenuNode(sender) is not null) Dispatcher.UIThread.Post(() => _vm.DuplicateCommand.Execute(null), DispatcherPriority.Background); }
    private void OnMenuFavorite(object? sender, RoutedEventArgs e) { if (MenuNode(sender) is not null) _vm.ToggleFavoriteCommand.Execute(null); }
    private void OnMenuCopyUser(object? sender, RoutedEventArgs e) { if (MenuNode(sender) is not null) _vm.CopyUserNameCommand.Execute(null); }
    private void OnMenuCopyPassword(object? sender, RoutedEventArgs e) { if (MenuNode(sender) is not null) _vm.CopyPasswordCommand.Execute(null); }
    private void OnNewMenuOpening(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout f) NewEntryMenu.Fill(f.Items, _vm, _vm.NewEntryParent);
    }

    private void OnMenuSaveTemplate(object? sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { Entry: { IsConnectable: true } entry }) Dispatcher.UIThread.Post(() => _vm.SaveAsTemplateDialog?.Invoke(entry), DispatcherPriority.Background);
    }

    private void OnMenuDelete(object? sender, RoutedEventArgs e) { if (MenuNode(sender) is not null) Dispatcher.UIThread.Post(() => _vm.DeleteCommand.Execute(null), DispatcherPriority.Background); }

    // ---------------- tabs ----------------

    private void OnTabClose(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SessionViewModel s) _vm.CloseSessionCommand.Execute(s);
        e.Handled = true;
    }

    private void OnTabMove(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SessionViewModel s) _vm.MoveToOtherPaneCommand.Execute(s);
    }
}
