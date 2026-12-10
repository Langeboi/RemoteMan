using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Model;
using RemoteMan.Core.Networking;
using RemoteMan.Desktop.Platform;
using RemoteMan.Desktop.Views.Integrations;
using RemoteMan.Protocols.Files;
using RemoteMan.Protocols.Ssh;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>A row in either pane.</summary>
public sealed record FileRow(string Name, string FullPath, bool IsDirectory, long Size, DateTime Modified, RemoteItem? Remote = null)
{
    public string SizeText => IsDirectory ? "" : Remote?.SizeText ?? new RemoteItem(Name, FullPath, false, Size, Modified).SizeText;
    public string ModifiedText => Modified == default ? "" : Modified.ToString("yyyy-MM-dd HH:mm");
}

/// <summary>SFTP / FTP tab: this computer on the left, the server on the right; drag, drop or use the arrows.</summary>
public sealed class FilesView : DockPanel
{
    private const string DragMarker = "remoteman-files:";
    private static readonly KnownHosts KnownHosts = new(AppPaths.KnownHosts);
    private static readonly Geometry FileGlyph = Geometry.Parse("M3.5,1.5 h6 l3,3 v10 h-9 z M9.5,1.5 v3 h3");
    private static readonly Geometry FolderGlyph = Geometry.Parse("M1.5,3.5 h4.5 l1.5,1.5 h7 v8 h-13 z");

    private readonly FilesSessionViewModel _vm;
    private readonly ListBox _localList = NewList("Files on this computer");
    private readonly ListBox _remoteList = NewList("Files on the server");
    private readonly TextBox _localPath = PathBox("Local folder");
    private readonly TextBox _remotePath = PathBox("Remote folder");
    private readonly TextBlock _remoteTitle = PaneTitle("Server");
    private readonly TextBlock _remoteState = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20), Classes = { "muted" } };
    private readonly TextBlock _transferText = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "muted" }, Text = "Drag files between the two sides, or from your file manager onto the server side." };
    private readonly ProgressBar _transferBar = new() { Height = 2, MinHeight = 2, Margin = new Thickness(0, 3, 0, 0), IsVisible = false, Maximum = 100 };
    private readonly Button _cancel = new() { Content = "Cancel", IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private IRemoteFiles? _remote;
    private CancellationTokenSource? _cts;
    private string _localDir = "";
    private bool _started;
    private Point? _dragStart;
    private PointerPressedEventArgs? _press;
    private ListBox? _dragFrom;

    public FilesView(FilesSessionViewModel vm)
    {
        _vm = vm;
        Background = AvaloniaThemes.GetBrush("Work");

        // Transfer status
        _cancel.Click += (_, _) => _cts?.Cancel();
        DockPanel.SetDock(_cancel, Dock.Right);
        var status = new DockPanel { Children = { _cancel, new StackPanel { Children = { _transferText, _transferBar } } } };
        var statusBar = new Border
        {
            Background = AvaloniaThemes.GetBrush("Panel"), BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(8, 4), Child = status,
        };
        DockPanel.SetDock(statusBar, Dock.Bottom);
        Children.Add(statusBar);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*") };

        // This computer
        _localPath.KeyDown += (_, e) => { if (e.Key == Key.Enter) NavigateLocal((_localPath.Text ?? "").Trim()); };
        var localHead = Header(PaneTitle("This computer"), _localPath,
            [Flat("↑", "Parent folder", (_, _) => LocalUp())],
            [Flat("⟳", "Refresh", (_, _) => NavigateLocal(_localDir))]);
        _localList.DoubleTapped += (_, _) => LocalOpen();
        _localList.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) LocalOpen();
            else if (e.Key == Key.Back) LocalUp();
            else if (e.Key == Key.F5) NavigateLocal(_localDir);
        };
        grid.Children.Add(Pane(localHead, _localList, 0));

        // Middle buttons
        var upload = new Button { Content = "→", Width = 34, Margin = new Thickness(0, 0, 0, 6), HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(upload, "Upload the selected files");
        Avalonia.Automation.AutomationProperties.SetName(upload, "Upload");
        upload.Click += async (_, _) => await UploadAsync(Selected(_localList).Select(r => r.FullPath).ToList());
        var download = new Button { Content = "←", Width = 34, HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(download, "Download the selected files");
        Avalonia.Automation.AutomationProperties.SetName(download, "Download");
        download.Click += async (_, _) => await DownloadAsync(Selected(_remoteList));
        var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0), Children = { upload, download } };
        Grid.SetColumn(middle, 1);
        grid.Children.Add(middle);

        // Server
        _remotePath.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await NavigateRemoteAsync((_remotePath.Text ?? "").Trim()); };
        var more = Flat("⋯", "More", (s, _) => RemoteMore((Control)s!));
        var remoteHead = Header(_remoteTitle, _remotePath,
            [Flat("↑", "Parent folder", async (_, _) => await RemoteUpAsync())],
            [more, Flat("⟳", "Refresh", async (_, _) => await RefreshRemoteAsync())]);
        _remoteList.DoubleTapped += async (_, _) => await RemoteOpenAsync();
        _remoteList.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) await RemoteOpenAsync();
            else if (e.Key == Key.Back) await RemoteUpAsync();
            else if (e.Key == Key.Delete) await DeleteSelectedAsync();
            else if (e.Key == Key.F5) await RefreshRemoteAsync();
        };
        grid.Children.Add(Pane(remoteHead, new Panel { Children = { _remoteList, _remoteState } }, 2));
        Children.Add(grid);

        // Drag between the sides, and files from the file manager onto either side.
        foreach (var list in new[] { _localList, _remoteList })
        {
            list.AddHandler(PointerPressedEvent, OnDragPress, RoutingStrategies.Tunnel);
            list.AddHandler(PointerMovedEvent, OnDragMove, RoutingStrategies.Tunnel);
            list.AddHandler(PointerReleasedEvent, (_, _) => _dragStart = null, RoutingStrategies.Tunnel);
            DragDrop.SetAllowDrop(list, true);
            list.AddHandler(DragDrop.DragOverEvent, OnDragOverList);
            list.AddHandler(DragDrop.DropEvent, OnDropList);
        }

        _vm.Disposed += (_, _) => { _cts?.Cancel(); _remote?.Dispose(); _remote = null; };
        AttachedToVisualTree += async (_, _) => await StartAsync();
    }

    private async Task StartAsync()
    {
        if (_started) return;
        _started = true;
        var start = _vm.Entry.Kind == EntryKind.Sftp && !string.IsNullOrWhiteSpace(_vm.Ssh.DownloadFolder)
            ? Environment.ExpandEnvironmentVariables(_vm.Ssh.DownloadFolder!) : SshView.DownloadsFolder();
        NavigateLocal(Directory.Exists(start) ? start : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        var label = _vm.Entry.Kind == EntryKind.Ftp ? (_vm.Ftp.UseTls ? "FTPS" : "FTP") : "SFTP";
        _remoteTitle.Text = _vm.Endpoint.Host;
        _remoteState.Text = $"Connecting to {_vm.Endpoint}…";
        _vm.StatusText = $"{label} connecting to {_vm.Endpoint}…";
        try
        {
            _remote = _vm.Entry.Kind == EntryKind.Ftp
                ? await FtpBrowser.ConnectAsync(_vm.Endpoint, _vm.Credential, _vm.Ftp)
                : await SftpBrowser.ConnectAsync(_vm.Endpoint, _vm.Credential, _vm.Ssh, KnownHosts, s => Dispatcher.UIThread.Post(() => _transferText.Text = s));
            _vm.StatusText = $"{label} {_vm.Endpoint}";
            _remoteState.Text = "";
            await NavigateRemoteAsync(_remote.CurrentDirectory);
        }
        catch (Exception ex)
        {
            _remoteState.Text = $"Couldn't connect: {ex.Message}";
            _vm.StatusText = $"{label} failed";
            _vm.ReportProblem(ConnectionProblem.FromException(ex, _vm.Entry.Kind));
        }
    }

    // ---------------- this computer ----------------

    private void NavigateLocal(string dir)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            static bool Shown(FileSystemInfo f) => !f.Name.StartsWith('.') && !f.Attributes.HasFlag(FileAttributes.Hidden);
            var rows = info.EnumerateDirectories().Where(Shown)
                .Select(d => new FileRow(d.Name, d.FullName, true, 0, d.LastWriteTime)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .Concat(info.EnumerateFiles().Where(Shown)
                    .Select(f => new FileRow(f.Name, f.FullName, false, f.Length, f.LastWriteTime)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                .ToList();
            _localDir = info.FullName;
            _localPath.Text = _localDir;
            _localList.ItemsSource = rows;
        }
        catch (Exception ex) { _transferText.Text = ex.Message; }
    }

    private void LocalUp() { if (Directory.GetParent(_localDir) is { } p) NavigateLocal(p.FullName); }

    private void LocalOpen()
    {
        if (_localList.SelectedItem is not FileRow r) return;
        if (r.IsDirectory) NavigateLocal(r.FullPath);
        else
        {
            try
            {
                var psi = OperatingSystem.IsWindows()
                    ? new System.Diagnostics.ProcessStartInfo(r.FullPath) { UseShellExecute = true }
                    : new System.Diagnostics.ProcessStartInfo("xdg-open") { ArgumentList = { r.FullPath }, UseShellExecute = false };
                System.Diagnostics.Process.Start(psi)?.Dispose();
            }
            catch (Exception ex) { _transferText.Text = ex.Message; }
        }
    }

    // ---------------- server ----------------

    private async Task NavigateRemoteAsync(string path)
    {
        if (_remote is null) return;
        try
        {
            var items = await _remote.ListAsync(path);
            _remotePath.Text = _remote.CurrentDirectory;
            _remoteList.ItemsSource = items.Select(i => new FileRow(i.Name, i.FullPath, i.IsDirectory, i.Size, i.Modified, i)).ToList();
        }
        catch (Exception ex) { _transferText.Text = ex.Message; }
    }

    private async Task RemoteUpAsync() { if (_remote is not null) await NavigateRemoteAsync(_remote.Parent(_remote.CurrentDirectory)); }
    private async Task RefreshRemoteAsync() { if (_remote is not null) await NavigateRemoteAsync(_remote.CurrentDirectory); }

    private async Task RemoteOpenAsync()
    {
        if (_remoteList.SelectedItem is not FileRow r) return;
        if (r.IsDirectory) await NavigateRemoteAsync(r.FullPath);
        else await DownloadAsync([r]);
    }

    private void RemoteMore(Control anchor)
    {
        var menu = new ContextMenu();
        var mk = new MenuItem { Header = "New folder…" };
        mk.Click += async (_, _) =>
        {
            if (_remote is null) return;
            var name = Dialogs.PromptText("New folder", "Name of the new folder", "", owner: TopLevel.GetTopLevel(this) as Window);
            if (string.IsNullOrWhiteSpace(name)) return;
            try
            {
                await _remote.CreateDirectoryAsync(_remote.Combine(_remote.CurrentDirectory, name.Trim()));
                await RefreshRemoteAsync();
            }
            catch (Exception ex) { _transferText.Text = ex.Message; }
        };
        menu.Items.Add(mk);
        var del = new MenuItem { Header = "Delete selected", InputGesture = new KeyGesture(Key.Delete) };
        del.Click += async (_, _) => await DeleteSelectedAsync();
        menu.Items.Add(del);
        menu.Open(anchor);
    }

    private async Task DeleteSelectedAsync()
    {
        if (_remote is null) return;
        var rows = Selected(_remoteList);
        if (rows.Count == 0) return;
        var what = rows.Count == 1 ? $"\"{rows[0].Name}\"" : $"{rows.Count} items";
        if (!Dialogs.Confirm($"Delete {what}?", $"It is deleted on {_vm.Endpoint.Host} and can't be undone.", "Delete", TopLevel.GetTopLevel(this) as Window)) return;
        var remote = _remote;
        await RunAsync("Deleting", async ct => { foreach (var r in rows) await remote.DeleteAsync(r.Remote!, ct); });
        await RefreshRemoteAsync();
    }

    // ---------------- transfers ----------------

    private static List<FileRow> Selected(ListBox list) => list.SelectedItems?.OfType<FileRow>().ToList() ?? [];

    private async Task UploadAsync(IReadOnlyCollection<string> paths)
    {
        if (_remote is null || paths.Count == 0) return;
        var remote = _remote;
        var dir = remote.CurrentDirectory;
        await RunAsync($"Uploading {paths.Count} item(s)", ct => remote.UploadAsync(paths, dir, Progress(), ct));
        await NavigateRemoteAsync(dir);
    }

    private async Task DownloadAsync(IReadOnlyCollection<FileRow> rows)
    {
        if (_remote is null || rows.Count == 0) return;
        var remote = _remote;
        var dir = _localDir;
        await RunAsync($"Downloading {rows.Count} item(s)", ct => remote.DownloadAsync(rows.Select(r => r.Remote!).ToList(), dir, Progress(), ct));
        NavigateLocal(dir);
    }

    private IProgress<TransferProgress> Progress() => new Progress<TransferProgress>(p =>
    {
        _transferText.Text = p.Total > 0 ? $"{p.File}  {p.Done * 100 / Math.Max(1, p.Total)}%" : p.File;
        _transferBar.IsVisible = true;
        _transferBar.Value = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
    });

    private async Task RunAsync(string label, Func<CancellationToken, Task> work)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _transferText.Text = label + "…";
        _cancel.IsVisible = true;
        try { await work(_cts.Token); _transferText.Text = label + ": done"; }
        catch (OperationCanceledException) { _transferText.Text = label + ": cancelled"; }
        catch (Exception ex) { _transferText.Text = $"{label}: {ex.Message}"; }
        finally { _cancel.IsVisible = false; _transferBar.IsVisible = false; }
    }

    // ---------------- drag and drop ----------------

    private void OnDragPress(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ListBox list || !e.GetCurrentPoint(list).Properties.IsLeftButtonPressed) return;
        _dragStart = e.GetPosition(this);
        _press = e;
        _dragFrom = list;
    }

    private async void OnDragMove(object? sender, PointerEventArgs e)
    {
        if (_dragStart is not { } start || _press is not { } press || sender is not ListBox list || list != _dragFrom) return;
        var d = e.GetPosition(this) - start;
        if (Math.Abs(d.X) < 6 && Math.Abs(d.Y) < 6) return;
        _dragStart = null;
        var rows = Selected(list);
        if (rows.Count == 0) return;
        var item = new DataTransferItem();
        item.Set(DataFormat.Text, DragMarker + (list == _localList ? "local" : "remote"));
        var data = new DataTransfer();
        data.Add(item);
        // Local files also drag out to the file manager and other apps.
        if (list == _localList && TopLevel.GetTopLevel(this)?.StorageProvider is { } sp)
            foreach (var r in rows)
            {
                IStorageItem? f = r.IsDirectory ? await sp.TryGetFolderFromPathAsync(r.FullPath) : await sp.TryGetFileFromPathAsync(r.FullPath);
                if (f is not null) data.Add(DataTransferItem.CreateFile(f));
            }
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
    }

    private static string? Source(DragEventArgs e)
    {
        var t = e.DataTransfer.TryGetText();
        return t is not null && t.StartsWith(DragMarker, StringComparison.Ordinal) ? t[DragMarker.Length..] : null;
    }

    private void OnDragOverList(object? sender, DragEventArgs e)
    {
        var source = Source(e);
        var ok = sender == _remoteList
            ? source != "remote" && e.DataTransfer.Contains(DataFormat.File)
            : source == "remote";
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDropList(object? sender, DragEventArgs e)
    {
        var source = Source(e);
        e.Handled = true;
        if (sender == _remoteList)
        {
            if (source == "remote") return;
            var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
            await UploadAsync(paths);
        }
        else if (source == "remote") await DownloadAsync(Selected(_remoteList));
    }

    // ---------------- building blocks ----------------

    private static ListBox NewList(string name)
    {
        var list = new ListBox
        {
            SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<FileRow>((r, _) => r is null ? null : Row(r), supportsRecycling: false),
            Classes = { "compact" },
        };
        Avalonia.Automation.AutomationProperties.SetName(list, name);
        return list;
    }

    private static Control Row(FileRow r)
    {
        var size = new TextBlock { Text = r.SizeText, FontSize = 11, Width = 70, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } };
        var modified = new TextBlock { Text = r.ModifiedText, FontSize = 11, Width = 120, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } };
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), Stretch = Stretch.None, StrokeThickness = 1.2, VerticalAlignment = VerticalAlignment.Center,
            Data = r.IsDirectory ? FolderGlyph : FileGlyph, Stroke = AvaloniaThemes.GetBrush(r.IsDirectory ? "FolderIcon" : "Faint"),
        };
        DockPanel.SetDock(size, Dock.Right);
        DockPanel.SetDock(modified, Dock.Right);
        DockPanel.SetDock(icon, Dock.Left);
        return new DockPanel
        {
            Height = 22, Background = Brushes.Transparent,
            Children = { size, modified, icon, new TextBlock { Text = r.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } },
        };
    }

    private static TextBox PathBox(string name)
    {
        var t = new TextBox { FontFamily = Ui.Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MinHeight = 22, Padding = new Thickness(6, 2) };
        Avalonia.Automation.AutomationProperties.SetName(t, name);
        return t;
    }

    private static TextBlock PaneTitle(string text) => new()
    {
        Text = text, FontWeight = FontWeight.SemiBold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0),
        MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static Button Flat(string text, string tip, EventHandler<RoutedEventArgs> click)
    {
        var b = new Button { Content = text, Padding = new Thickness(6, 0), MinHeight = 0, Height = 22, Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(b, tip);
        Avalonia.Automation.AutomationProperties.SetName(b, tip);
        b.Click += click;
        return b;
    }

    private static Border Header(TextBlock title, TextBox path, Control[] left, Control[] right)
    {
        var d = new DockPanel();
        DockPanel.SetDock(title, Dock.Left);
        d.Children.Add(title);
        foreach (var c in left) { DockPanel.SetDock(c, Dock.Left); d.Children.Add(c); }
        foreach (var c in right) { DockPanel.SetDock(c, Dock.Right); d.Children.Add(c); }
        d.Children.Add(path);
        return new Border { Height = 32, BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(4, 0), Child = d };
    }

    private static DockPanel Pane(Control header, Control body, int column)
    {
        DockPanel.SetDock(header, Dock.Top);
        var p = new DockPanel { Background = AvaloniaThemes.GetBrush("Panel"), Children = { header, body } };
        Grid.SetColumn(p, column);
        return p;
    }
}

