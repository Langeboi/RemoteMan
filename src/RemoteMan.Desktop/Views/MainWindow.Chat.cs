using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RemoteMan.App.ViewModels;
using RemoteMan.Desktop.Views.Chat;
using RemoteMan.Desktop.Views.Sharing;

namespace RemoteMan.Desktop.Views;

/// <summary>Team chat, the pop-up notices, and sharing a session with teammates.</summary>
public partial class MainWindow
{
    private ChatPanel? _chatPanel;
    private NoticeHost? _notices;

    private void SetUpChatAndSharing()
    {
        var chat = _vm.Chat;
        _chatPanel = new ChatPanel(chat) { ResolveEntry = id => _vm.Store?.Get(id) };
        ChatHost.Child = _chatPanel;
        _notices = new NoticeHost(this, StatusBar, Body, _vm);

        chat.GiphySetupRequested += (_, _) => Dispatcher.UIThread.Post(OpenGiphySettings);
        chat.NewGroupDialog = users =>
        {
            var w = new NewChatGroupWindow(users);
            return Dialogs.RunModal<bool?>(w, this) == true ? (w.GroupName, w.Members) : null;
        };
        Activated += (_, _) => { _vm.IsWindowActive = true; chat.WindowActivated(); };
        Deactivated += (_, _) => { _vm.IsWindowActive = false; chat.IsPickerOpen = false; };
        // A message while RemoteMan is in the background: ask the desktop to flag the window.
        _vm.ChatAttention += (_, _) => Dispatcher.UIThread.Post(() => { if (!IsActive) Activate(); });

        _vm.PickInvitees = (online, entryName, chatAvailable) =>
            Dialogs.RunModal<ShareInviteChoice?>(new ShareInviteWindow(online, entryName, chatAvailable), this);
    }

    /// <summary>☰ > Chat GIFs (GIPHY), also opened by the chat's GIF button while no key is set.</summary>
    private void OpenGiphySettings()
    {
        if (_vm.Integrations is not { } ints) { _vm.Message = "Open a shared data source first"; return; }
        if (Dialogs.RunModal<bool?>(new GiphySettingsWindow(ints), this) != true) return;
        _vm.Chat.GiphyChanged();
        _vm.Message = ints.GiphyApiKey is null ? "GIF search is off for everyone" : "GIF search is on for everyone on this database";
    }

    /// <summary>Clicking someone in "who's online" opens a direct conversation with them.</summary>
    private void OnAvatarClick(object? sender, PointerReleasedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not PresenceChip chip || !_vm.Chat.IsAvailable) return;
        if (chip.User is { } user) _vm.Chat.OpenDirect(user); else _vm.Chat.IsOpen = true;
        e.Handled = true;
    }

    private void ToggleChat()
    {
        if (_vm.Chat.IsAvailable) _vm.Chat.IsOpen = !_vm.Chat.IsOpen;
    }

    // ---------------- sharing ----------------

    private static object? MenuContext(ContextMenu menu) =>
        menu.DataContext ?? menu.PlacementTarget?.DataContext ?? (menu.Parent as Control)?.DataContext;

    // The menus pick up their row's DataContext only once open the first time, so they're set up again when opened.
    private void OnTabMenuOpened(object? sender, RoutedEventArgs e) => OnTabMenuOpening(sender, new System.ComponentModel.CancelEventArgs());
    private void OnEntryMenuOpened(object? sender, RoutedEventArgs e) => OnEntryMenuOpening(sender, new System.ComponentModel.CancelEventArgs());

    private void OnTabMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // On the first open the menu hasn't picked up its owner's DataContext yet, so read the owner's.
        if (sender is not ContextMenu menu || MenuContext(menu) is not SessionViewModel s) return;
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.IsVisible = item.Tag switch
            {
                "share" => CanShareTab(s),
                "stopshare" => _vm.IsHosting(s),
                _ => true,
            };
    }

    /// <summary>SSH tabs share their terminal. Sharing an RDP picture needs a screen-sharing engine Linux doesn't have yet.</summary>
    private bool CanShareTab(SessionViewModel s) =>
        _vm.CanShareSessions && s.CanShare && s is SshSessionViewModel && s is not SharedSessionViewModel;

    private void OnShareTab(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SessionViewModel s) Dispatcher.UIThread.Post(() => _ = _vm.ShareSessionAsync(s), DispatcherPriority.Background);
    }

    private void OnStopShareTab(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SessionViewModel s) _ = _vm.StopSharingAsync(s);
    }

    private void OnEntryMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is not ContextMenu menu || MenuContext(menu) is not EntryNode n) return;
        // The Zabbix and Oxidized items act on the selected entry, like the rest of the menu.
        Tree.SelectedItem = n;
        _vm.Selected = n.IsRoot ? null : n;
        var connectable = n.Entry.IsConnectable && !n.IsRoot;
        // The node can hold the entry as it was when the tree was built; the store has the saved links.
        var saved = _vm.Store?.Entries.FirstOrDefault(x => x.Id == n.Entry.Id) ?? n.Entry;
        var zbxLinked = !string.IsNullOrEmpty(saved.ZabbixHostId);
        var oxLinked = !string.IsNullOrEmpty(saved.OxidizedNode);
        bool Integration(string? tag) => tag switch
        {
            "zbxopen" => connectable && _vm.SelectedZabbixLinked,
            "zbxlink" => connectable && _vm.ZabbixActive && !zbxLinked,
            "zbxchange" => connectable && _vm.ZabbixActive && zbxLinked,
            "oxbackups" => connectable && _vm.OxidizedActive,
            "oxlink" => connectable && _vm.OxidizedActive && !oxLinked,
            "oxchange" => connectable && _vm.OxidizedActive && oxLinked,
            "oxopen" => connectable && _vm.SelectedOxidizedLinked,
            "scanfolder" => n.IsFolder && !n.IsRoot,
            _ => false,
        };
        foreach (var sep in menu.Items.OfType<Separator>().Where(s => s.Tag is "intsep"))
            sep.IsVisible = menu.Items.OfType<MenuItem>().Any(i => i.Tag is string t && Integration(t));
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.IsVisible = item.Tag switch
            {
                "zbxopen" or "zbxlink" or "zbxchange" or "oxbackups" or "oxopen" or "oxlink" or "oxchange" or "scanfolder" => Integration((string)item.Tag),
                "share" => _vm.CanShareSessions && n.Entry.IsConnectable && n.Entry.Kind is RemoteMan.Core.Model.EntryKind.Ssh or RemoteMan.Core.Model.EntryKind.Telnet or RemoteMan.Core.Model.EntryKind.Serial,
                "chat" => _vm.Chat.IsAvailable && !n.IsRoot,
                _ => true,
            };
    }

    private void OnZSettings(object? sender, RoutedEventArgs e)
    {
        ZButton.Flyout?.Hide();
        Dispatcher.UIThread.Post(() => _vm.ZabbixSettingsCommand.Execute(null), DispatcherPriority.Background);
    }

    private void OnZImport(object? sender, RoutedEventArgs e)
    {
        ZButton.Flyout?.Hide();
        Dispatcher.UIThread.Post(() => _vm.ImportFromZabbixCommand.Execute(null), DispatcherPriority.Background);
    }

    private void OnMenuIntegration(object? sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is not { } node || sender is not MenuItem { Tag: string tag }) return;
        if (tag == "scanfolder")
        {
            Dispatcher.UIThread.Post(() => _vm.NetworkScanDialog?.Invoke(node.Entry.Id), DispatcherPriority.Background);
            return;
        }
        System.Windows.Input.ICommand? cmd = tag switch
        {
            "zbxopen" => _vm.OpenInZabbixCommand,
            "zbxlink" or "zbxchange" => _vm.LinkToZabbixCommand,
            "oxbackups" => _vm.OpenConfigBackupsCommand,
            "oxopen" => _vm.OpenInOxidizedCommand,
            "oxlink" or "oxchange" => _vm.LinkToOxidizedCommand,
            _ => null,
        };
        if (cmd is not null) Dispatcher.UIThread.Post(() => cmd.Execute(null), DispatcherPriority.Background);
    }

    private void OnMenuShare(object? sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { } n) Dispatcher.UIThread.Post(() => _ = _vm.ShareEntryAsync(n), DispatcherPriority.Background);
    }

    private void OnMenuSendInChat(object? sender, RoutedEventArgs e)
    {
        if (MenuNode(sender) is { } n) _vm.Chat.ShareEntry(n.Entry);
    }

    /// <summary>Ctrl+Shift+M toggles chat; Ctrl+Shift+S shares the selected entry's session.</summary>
    private bool OnChatShortcut(KeyEventArgs e)
    {
        if (e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift)) return false;
        if (e.Key == Key.M && _vm.Chat.IsAvailable) { ToggleChat(); return true; }
        if (e.Key == Key.A) { ToggleAi(); return true; }
        if (e.Key == Key.S && _vm.Selected is { } n && _vm.CanShareSessions && n.Entry.IsConnectable)
        {
            Dispatcher.UIThread.Post(() => _ = _vm.ShareEntryAsync(n), DispatcherPriority.Background);
            return true;
        }
        return false;
    }
}
