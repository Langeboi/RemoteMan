using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Desktop.Platform;
using RemoteMan.Protocols.Ssh;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>A tick box for an open SSH tab, in the snippet "Send to" row and the broadcast bar.</summary>
public sealed partial class SessionTick(SshSessionViewModel session) : ObservableObject
{
    public SshSessionViewModel Session { get; } = session;
    public string Title => Session.Title;
    public bool IsConnected => Session.IsConnected;
    [ObservableProperty] private bool _isChecked;
    internal bool Syncing { get; set; }
}

/// <summary>A heading row in the snippet list: click it to fold the group away.</summary>
public sealed record SnippetHeader(string Key, string Name, int Count, bool Folded);

/// <summary>
/// The SSH tab around the terminal, as on Windows: a Files panel (SFTP on the same login), a Snippets panel
/// (saved commands sent to this and other SSH tabs), broadcast typing, and the terminal look menu.
/// Telnet and serial tabs get the snippets and the look menu.
/// </summary>
public sealed class SshView : Grid
{
    private readonly SshSessionViewModel _vm;
    private readonly MainViewModel _main;
    private readonly TerminalView _term;
    private static readonly FontFamily Mono = new("Cascadia Mono, DejaVu Sans Mono, Liberation Mono, monospace");

    // side strip
    private readonly ToggleButton _filesToggle, _snippetsToggle, _broadcastToggle;
    private readonly Button _lookButton;

    // files
    private readonly DockPanel _filesPanel = new();
    private readonly TextBox _remotePath = new() { FontFamily = Mono, FontSize = 11, BorderThickness = new Thickness(0), Background = Brushes.Transparent, MinHeight = 0, Padding = new Thickness(4, 2) };
    private readonly ListBox _remoteList = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly TextBlock _transferText = new() { FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _transferBar = new() { Height = 2, MinHeight = 2, Margin = new Thickness(0, 2, 0, 0), IsVisible = false, Maximum = 100 };
    private SftpBrowser? _sftp;
    private CancellationTokenSource? _transferCts;

    // snippets
    private readonly DockPanel _snippetsPanel = new();
    private readonly TextBox _snippetFilter = new() { PlaceholderText = "Filter snippets", BorderThickness = new Thickness(0), Background = Brushes.Transparent, MinHeight = 0, Padding = new Thickness(4, 2) };
    private readonly ComboBox _categoryBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 0, Padding = new Thickness(6, 1) };
    private readonly ListBox _snippetList = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly ItemsControl _targetList = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly CheckBox _pressEnter = new() { Content = "Also press Enter (run it now)" };
    private readonly TextBlock _sendLabel = new() { Text = "Send", TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _sendButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _snippetStatus = new()
    {
        FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
        Text = "Snippets are typed, not run: check them, fill in what's missing, press Enter. Double-click sends to this tab only.",
    };
    private readonly ObservableCollection<SessionTick> _targets = new();
    private bool _snippetsHooked, _settingCategories, _settingSelection;
    private Guid? _selectedSnippet;
    private const string AllCategories = "All snippets";
    /// <summary>Shared by all SSH tabs for this run: the chosen category and folded groups.</summary>
    private static string? _category;
    private static readonly HashSet<string> Folded = new(StringComparer.OrdinalIgnoreCase);

    // broadcast
    private readonly Border _broadcastBar = new() { IsVisible = false, Padding = new Thickness(8, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
    private readonly TextBlock _broadcastLabel = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
    private readonly ItemsControl _broadcastList = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ObservableCollection<SessionTick> _btargets = new();
    private bool _bsyncing, _closed;
    private DateTime _lastEsc;

    public SshView(SshSessionViewModel vm, MainViewModel main)
    {
        _vm = vm;
        _main = main;
        _term = new TerminalView(vm) { Input = SendInput, PasteFiles = paths => UploadAsync(paths) };
        _term.Shortcut = k => OnShortcut(k);
        Background = AvaloniaThemes.GetBrush("Work");
        ColumnDefinitions = new ColumnDefinitions("*,0,0,22");

        // ---- terminal and broadcast bar ----
        var left = new DockPanel();
        BuildBroadcastBar();
        DockPanel.SetDock(_broadcastBar, Dock.Top);
        left.Children.Add(_broadcastBar);
        left.Children.Add(_term);
        Children.Add(left);
        var split = new Border { Background = AvaloniaThemes.GetBrush("Border") };
        SetColumn(split, 1);
        Children.Add(split);

        BuildFilesPanel();
        BuildSnippetsPanel();
        SetColumn(_filesPanel, 2);
        SetColumn(_snippetsPanel, 2);
        Children.Add(_filesPanel);
        Children.Add(_snippetsPanel);

        // ---- side strip ----
        ToggleButton StripToggle(string text, double height, string tip)
        {
            var t = new ToggleButton
            {
                Height = height, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                Foreground = AvaloniaThemes.GetBrush("Muted"),
                Content = new LayoutTransformControl { LayoutTransform = new RotateTransform(90), Child = new TextBlock { Text = text, FontSize = 11 } },
            };
            t.Classes.Add("strip");
            ToolTip.SetTip(t, tip);
            Avalonia.Automation.AutomationProperties.SetName(t, tip);
            return t;
        }
        var ssh = vm.Entry.Kind == EntryKind.Ssh;
        _filesToggle = StripToggle("Files", 64, "Files (SFTP, Ctrl+Shift+E)");
        _filesToggle.IsVisible = ssh;
        _snippetsToggle = StripToggle("Snippets", 74, "Snippets (Ctrl+Shift+S)");
        _broadcastToggle = StripToggle("Broadcast", 84, "Broadcast: type once into several SSH tabs (Ctrl+Shift+M)");
        _broadcastToggle.IsVisible = ssh;
        _lookButton = new Button
        {
            Height = 22, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            Foreground = AvaloniaThemes.GetBrush("Muted"), Content = new TextBlock { Text = "Aa", FontSize = 11 },
        };
        ToolTip.SetTip(_lookButton, "Terminal look: theme, font, size, scrollback. Find: Ctrl+Shift+F.");
        var stripStack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        stripStack.Children.Add(_filesToggle);
        stripStack.Children.Add(_snippetsToggle);
        stripStack.Children.Add(_broadcastToggle);
        stripStack.Children.Add(_lookButton);
        var strip = new Border
        {
            Background = AvaloniaThemes.GetBrush("Panel"), BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(1, 0, 0, 0),
            Child = stripStack,
        };
        DragDrop.SetAllowDrop(strip, ssh);
        strip.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        strip.AddHandler(DragDrop.DropEvent, OnDrop);
        SetColumn(strip, 3);
        Children.Add(strip);

        _filesToggle.IsCheckedChanged += async (_, _) =>
        {
            var open = _filesToggle.IsChecked == true;
            if (open) _snippetsToggle.IsChecked = false;
            _filesPanel.IsVisible = open;
            LayoutSidePanel();
            if (open) await EnsureSftpAsync();
        };
        _snippetsToggle.IsCheckedChanged += (_, _) =>
        {
            var open = _snippetsToggle.IsChecked == true;
            if (open) _filesToggle.IsChecked = false;
            _snippetsPanel.IsVisible = open;
            LayoutSidePanel();
            if (open) EnsureSnippets();
        };
        _broadcastToggle.IsCheckedChanged += (_, _) =>
        {
            if (_bsyncing) return;
            if (_broadcastToggle.IsChecked == true) _main.StartBroadcast(_vm);
            else _main.StopBroadcast();
        };
        _lookButton.Click += (_, _) => ShowLookMenu();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);

        _main.BroadcastChanged += OnBroadcastChanged;
        _main.Sessions.CollectionChanged += OnSessionsChanged;
        vm.Disposed += (_, _) => Close();
        RefreshBroadcast();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift)) return;
        e.Handled = OnShortcut(e.Key switch { Key.E => "E", Key.M => "M", Key.S => "S", _ => "" });
    }

    private bool OnShortcut(string key)
    {
        switch (key)
        {
            case "E" when _filesToggle.IsVisible: _filesToggle.IsChecked = _filesToggle.IsChecked != true; return true;
            case "M" when _broadcastToggle.IsVisible: ToggleBroadcast(); return true;
            case "M" when _main.Chat.IsAvailable: _main.Chat.IsOpen = !_main.Chat.IsOpen; return true;
            case "A" when Dialogs.Owner is MainWindow mw: mw.ToggleAi(); return true;
            case "S":
                _snippetsToggle.IsChecked = _snippetsToggle.IsChecked != true;
                if (_snippetsToggle.IsChecked == true) _snippetFilter.Focus();
                return true;
            default: return false;
        }
    }

    private void LayoutSidePanel()
    {
        var files = _filesToggle.IsChecked == true;
        var open = files || _snippetsToggle.IsChecked == true;
        ColumnDefinitions[2].Width = open ? new GridLength(files ? 300 : 290) : new GridLength(0);
        ColumnDefinitions[1].Width = open ? new GridLength(1) : new GridLength(0);
    }

    private static Border Bar(Control child, bool top, double height = double.NaN) => new()
    {
        Height = height, Child = child, BorderBrush = AvaloniaThemes.GetBrush("Border"),
        BorderThickness = top ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0),
    };

    private static Button Flat(string text, string tip, EventHandler<RoutedEventArgs> click)
    {
        var b = new Button { Content = text, Padding = new Thickness(6, 0), MinHeight = 0, Height = 22, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(b, tip);
        Avalonia.Automation.AutomationProperties.SetName(b, tip);
        b.Click += click;
        return b;
    }

    // ================= Files (SFTP) =================

    private void BuildFilesPanel()
    {
        _filesPanel.Background = AvaloniaThemes.GetBrush("Panel");
        _filesPanel.IsVisible = false;
        var top = new DockPanel { Margin = new Thickness(2, 0) };
        var up = Flat("↑", "Parent folder", async (_, _) => { if (_sftp is not null) await NavigateAsync(SftpBrowser.Parent(_sftp.CurrentDirectory)); });
        var refresh = Flat("⟳", "Refresh", async (_, _) => { if (_sftp is not null) await NavigateAsync(_sftp.CurrentDirectory); });
        DockPanel.SetDock(up, Dock.Left); DockPanel.SetDock(refresh, Dock.Right);
        top.Children.Add(up); top.Children.Add(refresh); top.Children.Add(_remotePath);
        _remotePath.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await NavigateAsync((_remotePath.Text ?? "").Trim()); };
        Avalonia.Automation.AutomationProperties.SetName(_remotePath, "Remote folder");
        var topBar = Bar(top, true, 26);

        var buttons = new DockPanel();
        var upload = new Button { Content = "Upload…" };
        var download = new Button { Content = "Download", Margin = new Thickness(4, 0, 0, 0) };
        ToolTip.SetTip(download, "Save the selection to your download folder");
        var delete = new Button { Content = "Delete" };
        DockPanel.SetDock(upload, Dock.Left); DockPanel.SetDock(download, Dock.Left); DockPanel.SetDock(delete, Dock.Right);
        buttons.Children.Add(upload); buttons.Children.Add(download); buttons.Children.Add(delete); buttons.Children.Add(new Border());
        _transferText.Foreground = AvaloniaThemes.GetBrush("Muted");
        var bottomStack = new StackPanel { Margin = new Thickness(4) };
        bottomStack.Children.Add(buttons);
        bottomStack.Children.Add(_transferText);
        bottomStack.Children.Add(_transferBar);
        var bottomBar = Bar(bottomStack, false);

        _remoteList.ItemTemplate = new FuncDataTemplate<RemoteItem>((item, _) =>
        {
            var d = new DockPanel { Height = 20 };
            var size = new TextBlock { Text = item?.SizeText ?? "", FontSize = 11, Foreground = AvaloniaThemes.GetBrush("Muted"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(size, Dock.Right);
            d.Children.Add(size);
            d.Children.Add(new TextBlock { Text = item?.IsDirectory == true ? "▸" : "·", Width = 14, Foreground = AvaloniaThemes.GetBrush("Faint"), VerticalAlignment = VerticalAlignment.Center });
            d.Children.Add(new TextBlock { Text = item?.Name ?? "", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            return d;
        }, true);
        _remoteList.Classes.Add("compact");
        _remoteList.DoubleTapped += async (_, _) =>
        {
            if (_remoteList.SelectedItem is not RemoteItem item) return;
            if (item.IsDirectory) await NavigateAsync(item.FullPath);
            else await DownloadAsync([item], reveal: true);
        };
        _remoteList.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Back && _sftp is not null) await NavigateAsync(SftpBrowser.Parent(_sftp.CurrentDirectory));
            else if (e.Key == Key.Enter && _remoteList.SelectedItem is RemoteItem { IsDirectory: true } d) await NavigateAsync(d.FullPath);
            else if (e.Key == Key.Delete) await DeleteAsync();
            else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
            {
                var paths = string.Join("\n", Selected().Select(i => i.FullPath));
                if (paths.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(paths);
            }
        };
        upload.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = "Upload to " + _sftp?.CurrentDirectory });
            var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (paths.Count > 0) await UploadAsync(paths);
        };
        download.Click += async (_, _) => await DownloadAsync(Selected(), reveal: true);
        delete.Click += async (_, _) => await DeleteAsync();

        DragDrop.SetAllowDrop(_filesPanel, true);
        _filesPanel.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        _filesPanel.AddHandler(DragDrop.DropEvent, OnDrop);

        DockPanel.SetDock(topBar, Dock.Top); DockPanel.SetDock(bottomBar, Dock.Bottom);
        _filesPanel.Children.Add(topBar);
        _filesPanel.Children.Add(bottomBar);
        _filesPanel.Children.Add(_remoteList);
    }

    private List<RemoteItem> Selected() => _remoteList.SelectedItems?.OfType<RemoteItem>().ToList() ?? [];

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
        if (paths.Count > 0) await UploadAsync(paths);
    }

    private async Task<bool> EnsureSftpAsync()
    {
        if (_sftp is not null) return true;
        if (_term.Ssh is not { } ssh) { _transferText.Text = "Not connected yet."; return false; }
        try
        {
            _transferText.Text = "Opening SFTP…";
            _sftp = await ssh.OpenSftpAsync();
            await NavigateAsync(_sftp.CurrentDirectory);
            _transferText.Text = "";
            return true;
        }
        catch (Exception ex)
        {
            _transferText.Text = $"SFTP unavailable: {ex.Message}";
            return false;
        }
    }

    private async Task NavigateAsync(string path)
    {
        if (_sftp is null) return;
        try
        {
            _remoteList.ItemsSource = await _sftp.ListAsync(path);
            _remotePath.Text = _sftp.CurrentDirectory;
        }
        catch (Exception ex) { _transferText.Text = ex.Message; }
    }

    private async Task DeleteAsync()
    {
        if (_sftp is null) return;
        var items = Selected();
        if (items.Count == 0) return;
        var what = items.Count == 1 ? items[0].Name : $"{items.Count} items";
        if (!Dialogs.Confirm($"Delete {what}?", $"It is deleted on {_vm.Endpoint.Host} and can't be undone.", "Delete", TopLevel.GetTopLevel(this) as Window)) return;
        try { foreach (var i in items) await _sftp.DeleteAsync(i); }
        catch (Exception ex) { _transferText.Text = ex.Message; }
        await NavigateAsync(_sftp.CurrentDirectory);
    }

    /// <summary>Uploads into the folder shown in the Files panel (opening it if needed).</summary>
    private async Task UploadAsync(IReadOnlyCollection<string> paths)
    {
        if (_vm.Entry.Kind != EntryKind.Ssh) return;
        if (_filesToggle.IsChecked != true) _filesToggle.IsChecked = true;
        if (!await EnsureSftpAsync() || _sftp is null) return;
        var target = _sftp.CurrentDirectory;
        var sftp = _sftp;
        await RunTransfer($"Uploading to {target}", ct => sftp.UploadAsync(paths, target, Progress(), ct));
        await NavigateAsync(target);
    }

    private async Task DownloadAsync(IReadOnlyCollection<RemoteItem> items, bool reveal)
    {
        if (_sftp is null || items.Count == 0) return;
        var folder = string.IsNullOrWhiteSpace(_vm.Settings.DownloadFolder) ? DownloadsFolder() : Environment.ExpandEnvironmentVariables(_vm.Settings.DownloadFolder!);
        Directory.CreateDirectory(folder);
        var sftp = _sftp;
        await RunTransfer($"Downloading to {folder}", ct => sftp.DownloadAsync(items, folder, Progress(), ct));
        if (reveal) Reveal(Path.Combine(folder, items.First().Name), folder);
    }

    /// <summary>The desktop's download folder (xdg-user-dir), or ~/Downloads.</summary>
    internal static string DownloadsFolder()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        try
        {
            using var p = Process.Start(new ProcessStartInfo("xdg-user-dir", "DOWNLOAD") { RedirectStandardOutput = true, UseShellExecute = false });
            var dir = p?.StandardOutput.ReadToEnd().Trim();
            p?.WaitForExit(2000);
            if (!string.IsNullOrEmpty(dir) && dir != Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) return dir;
        }
        catch (Exception) { /* no xdg-user-dirs */ }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>Shows the file in the file manager (selected where the file manager supports it), else opens its folder.</summary>
    private static void Reveal(string file, string folder)
    {
        try
        {
            if (OperatingSystem.IsWindows()) { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true }); return; }
            // The FileManager1 D-Bus interface selects the file in Nautilus, Dolphin, Nemo, Caja and Thunar.
            var uri = new Uri(file).AbsoluteUri;
            var p = Process.Start(new ProcessStartInfo("dbus-send",
                $"--session --print-reply --dest=org.freedesktop.FileManager1 /org/freedesktop/FileManager1 org.freedesktop.FileManager1.ShowItems array:string:\"{uri}\" string:\"\"")
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p is not null && p.WaitForExit(2000) && p.ExitCode == 0) return;
        }
        catch (Exception) { /* no D-Bus file manager */ }
        try { Process.Start(new ProcessStartInfo("xdg-open", $"\"{folder}\"") { UseShellExecute = false }); }
        catch (Exception) { }
    }

    private IProgress<TransferProgress> Progress()
    {
        var sw = Stopwatch.StartNew();
        long lastDone = 0, lastTick = 0;
        double speed = 0;
        return new Progress<TransferProgress>(p =>
        {
            var now = sw.ElapsedMilliseconds;
            if (now - lastTick > 250)
            {
                speed = (p.Done - lastDone) * 1000.0 / Math.Max(1, now - lastTick);
                lastTick = now; lastDone = p.Done;
            }
            if (p.Done < lastDone) lastDone = 0;
            _transferBar.Value = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
            _transferText.Text = $"{p.File}  {p.Done / 1048576.0:0.0}/{p.Total / 1048576.0:0.0} MB  {speed / 1048576.0:0.0} MB/s";
        });
    }

    private async Task RunTransfer(string label, Func<CancellationToken, Task> work)
    {
        _transferCts?.Cancel();
        _transferCts = new CancellationTokenSource();
        _transferBar.IsVisible = true;
        _transferText.Text = label + "…";
        var sw = Stopwatch.StartNew();
        try
        {
            await work(_transferCts.Token);
            _transferText.Text = $"Done in {sw.Elapsed.TotalSeconds:0.0} s";
        }
        catch (OperationCanceledException) { _transferText.Text = "Cancelled"; }
        catch (Exception ex) { _transferText.Text = ex.Message; }
        finally { _transferBar.IsVisible = false; }
    }

    // ================= Snippets =================

    private void BuildSnippetsPanel()
    {
        _snippetsPanel.Background = AvaloniaThemes.GetBrush("Panel");
        _snippetsPanel.IsVisible = false;
        var head = new DockPanel { Margin = new Thickness(6, 0, 2, 0) };
        var more = Flat("⋯", "More snippet actions", (s, _) => ShowSnippetMore((Control)s!));
        var add = Flat("+", "New snippet", async (_, _) => await NewSnippetAsync());
        DockPanel.SetDock(more, Dock.Right); DockPanel.SetDock(add, Dock.Right);
        head.Children.Add(more); head.Children.Add(add); head.Children.Add(_snippetFilter);
        Avalonia.Automation.AutomationProperties.SetName(_snippetFilter, "Filter snippets");
        var headBar = Bar(head, true, 26);
        ToolTip.SetTip(_categoryBox, "Snippet category. Name a snippet's group \"Category/Group\" to file it, e.g. Debian/Network.");
        var catBar = Bar(new Border { Padding = new Thickness(6, 2), Child = _categoryBox }, true);

        var muted = AvaloniaThemes.GetBrush("Muted");
        _targetList.ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel());
        _targetList.ItemTemplate = TickTemplate(accent: true);
        _targetList.ItemsSource = _targets;
        _pressEnter.Foreground = muted;
        ToolTip.SetTip(_pressEnter, "Off: the snippet is only typed, so you can check it and fill in an IP or interface before pressing Enter");
        _sendButton.Classes.Add("accent");
        _sendButton.Content = _sendLabel;
        var edit = new Button { Content = "Edit", Margin = new Thickness(6, 0, 0, 0) };
        var sendRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(edit, Dock.Right);
        sendRow.Children.Add(edit);
        sendRow.Children.Add(_sendButton);
        _snippetStatus.Foreground = muted;
        var foot = new StackPanel();
        foot.Children.Add(new TextBlock { Text = "Send to", Foreground = muted, FontSize = 11 });
        foot.Children.Add(_targetList);
        foot.Children.Add(_pressEnter);
        foot.Children.Add(sendRow);
        foot.Children.Add(_snippetStatus);
        var footBar = new Border
        {
            Child = foot, Padding = new Thickness(8, 6), Background = AvaloniaThemes.GetBrush("Panel2"),
            BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(0, 1, 0, 0),
        };

        _snippetList.Classes.Add("compact");
        _snippetList.DataTemplates.Add(new FuncDataTemplate<SnippetHeader>((h, _) =>
        {
            var t = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = muted, Margin = new Thickness(0, 4, 0, 1) };
            t.Inlines = new Avalonia.Controls.Documents.InlineCollection
            {
                new Avalonia.Controls.Documents.Run((h?.Folded == true ? "▸ " : "▾ ") + h?.Name),
                new Avalonia.Controls.Documents.Run("  " + h?.Count) { Foreground = AvaloniaThemes.GetBrush("Faint") },
            };
            return t;
        }, true));
        _snippetList.DataTemplates.Add(new FuncDataTemplate<Entry>((e, _) =>
        {
            var s = new StackPanel { Margin = new Thickness(10, 1, 0, 1) };
            var top = new DockPanel();
            if (e?.Snippet?.NeedsValue == true)
            {
                var fill = new TextBlock { Text = "fill in", FontSize = 10, Foreground = AvaloniaThemes.GetBrush("Presence"), Margin = new Thickness(6, 0, 0, 0) };
                ToolTip.SetTip(fill, "Add the value it asks for (IP, interface, name) after it, then press Enter");
                DockPanel.SetDock(fill, Dock.Right);
                top.Children.Add(fill);
            }
            top.Children.Add(new TextBlock { Text = e?.Name ?? "", TextTrimming = TextTrimming.CharacterEllipsis });
            s.Children.Add(top);
            s.Children.Add(new TextBlock
            {
                Text = e?.Snippet?.Command ?? "", FontFamily = Mono, FontSize = 10.5, Foreground = muted,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 15,
            });
            ToolTip.SetTip(s, e?.Snippet?.Command);
            return s;
        }, true));
        var menu = new ContextMenu();
        MenuItem Mi(string h, Action a) { var m = new MenuItem { Header = h }; m.Click += (_, _) => Dispatcher.UIThread.Post(a, DispatcherPriority.Background); return m; }
        menu.Items.Add(Mi("Send to this tab", () => SendSelected(onlyHere: true)));
        menu.Items.Add(Mi("Edit…", () => _ = EditSelectedAsync()));
        menu.Items.Add(Mi("Duplicate…", () => _ = DuplicateSelectedAsync()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Mi("Delete", () => _ = DeleteSelectedAsync()));
        _snippetList.ContextMenu = menu;

        _snippetList.SelectionChanged += (_, _) =>
        {
            if (_settingSelection) return;
            if (_snippetList.SelectedItem is SnippetHeader h)
            {
                if (!Folded.Remove(h.Key)) Folded.Add(h.Key);
                RefreshSnippetList();
                return;
            }
            if (_snippetList.SelectedItem is Entry sel) _selectedSnippet = sel.Id;
            UpdateSendLabel();
        };
        _snippetList.DoubleTapped += (_, _) => { if (_snippetList.SelectedItem is Entry) SendSelected(onlyHere: true); };
        _snippetList.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { SendSelected(onlyHere: e.KeyModifiers != KeyModifiers.Control); e.Handled = true; }
            else if (e.Key == Key.Delete) await DeleteSelectedAsync();
            else if (e.Key == Key.F2) await EditSelectedAsync();
        };
        _snippetFilter.TextChanged += (_, _) => RefreshSnippetList();
        _snippetFilter.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Down) { _snippetList.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter) { SendSelected(onlyHere: e.KeyModifiers != KeyModifiers.Control); e.Handled = true; }
            else if (e.Key == Key.Escape) { _snippetFilter.Text = ""; e.Handled = true; }
        };
        _categoryBox.SelectionChanged += (_, _) =>
        {
            if (_categoryBox.SelectedItem is not string cat) return;
            if (!_settingCategories) _category = cat;
            RefreshSnippetList();
        };
        _sendButton.Click += (_, _) => SendSelected(onlyHere: false);
        edit.Click += async (_, _) => await EditSelectedAsync();

        DockPanel.SetDock(headBar, Dock.Top); DockPanel.SetDock(catBar, Dock.Top); DockPanel.SetDock(footBar, Dock.Bottom);
        _snippetsPanel.Children.Add(headBar);
        _snippetsPanel.Children.Add(catBar);
        _snippetsPanel.Children.Add(footBar);
        _snippetsPanel.Children.Add(_snippetList);
    }

    private static FuncDataTemplate<SessionTick> TickTemplate(bool accent) => new((t, _) =>
    {
        var box = new CheckBox { Margin = new Thickness(0, 0), MinHeight = 0, Padding = new Thickness(4, 0, 0, 0) };
        box.Bind(ContentControl.ContentProperty, new Avalonia.Data.Binding(nameof(SessionTick.Title)));
        box.Bind(ToggleButton.IsCheckedProperty, new Avalonia.Data.Binding(nameof(SessionTick.IsChecked)) { Mode = Avalonia.Data.BindingMode.TwoWay });
        if (!accent) box.Bind(IsEnabledProperty, new Avalonia.Data.Binding(nameof(SessionTick.IsConnected)));
        var border = new Border
        {
            CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Padding = new Thickness(5, 1), Margin = new Thickness(0, 0, 4, 4),
            Child = box,
        };
        void Paint()
        {
            var on = t?.IsChecked == true;
            border.BorderBrush = on ? (accent ? AvaloniaThemes.GetBrush("Accent") : new SolidColorBrush(Color.Parse("#5A4522"))) : AvaloniaThemes.GetBrush("InputBorder");
            border.Background = on ? (accent ? AvaloniaThemes.GetBrush("SelectRow") : new SolidColorBrush(Color.Parse("#3A2D17"))) : Brushes.Transparent;
        }
        if (t is not null) t.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SessionTick.IsChecked)) Paint(); };
        Paint();
        return border;
    }, true);

    private void EnsureSnippets()
    {
        if (!_snippetsHooked)
        {
            _snippetsHooked = true;
            _main.SnippetsChanged += OnSnippetsChanged;
            RefreshCategories();
        }
        RefreshTargets();
        RefreshSnippetList();
    }

    private void OnSnippetsChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() => { RefreshCategories(); RefreshSnippetList(); });

    private void RefreshCategories()
    {
        var cats = _main.Snippets.Select(s => s.Snippet?.Category ?? SnippetData.DefaultCategory)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).Prepend(AllCategories).ToList();
        var want = _category ?? cats.Skip(1).FirstOrDefault() ?? AllCategories;
        _settingCategories = true;
        _categoryBox.ItemsSource = cats;
        _categoryBox.SelectedItem = cats.FirstOrDefault(c => string.Equals(c, want, StringComparison.OrdinalIgnoreCase)) ?? AllCategories;
        _settingCategories = false;
    }

    private static bool MatchesFilter(Entry e, string f) =>
        f.Length == 0 || e.Name.Contains(f, StringComparison.OrdinalIgnoreCase) ||
        (e.Snippet?.Command.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (e.Snippet?.Group?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// One category at a time keeps the list short; typing in the filter searches every category.
    /// Groups are headings that fold away when clicked.
    /// </summary>
    private void RefreshSnippetList()
    {
        var f = (_snippetFilter.Text ?? "").Trim();
        var cat = _categoryBox.SelectedItem as string;
        var showCategory = f.Length > 0 || cat is null or AllCategories;
        var shown = _main.Snippets.Where(e => f.Length > 0 ? MatchesFilter(e, f)
            : cat is null or AllCategories || string.Equals(e.Snippet?.Category, cat, StringComparison.OrdinalIgnoreCase));
        string Group(Entry e) => e.Snippet is not { } s ? "Other" : showCategory ? $"{s.Category} · {s.SubGroup}" : s.SubGroup;
        var rows = new List<object>();
        foreach (var g in shown.GroupBy(Group, StringComparer.OrdinalIgnoreCase))
        {
            var folded = f.Length == 0 && Folded.Contains(g.Key);
            rows.Add(new SnippetHeader(g.Key, g.Key, g.Count(), folded));
            if (!folded) rows.AddRange(g);
        }
        _settingSelection = true;
        _snippetList.ItemsSource = rows;
        var keep = _selectedSnippet is { } id ? rows.OfType<Entry>().FirstOrDefault(x => x.Id == id) : null;
        _snippetList.SelectedItem = keep ?? rows.OfType<Entry>().FirstOrDefault();
        if (_snippetList.SelectedItem is Entry sel) _selectedSnippet = sel.Id;
        _settingSelection = false;
        UpdateSendLabel();
    }

    /// <summary>Keeps the "Send to" row in step with the open SSH tabs; this tab is ticked by default.</summary>
    private void RefreshTargets()
    {
        var open = _main.SshSessions.ToList();
        foreach (var t in _targets.Where(t => !open.Contains(t.Session)).ToList()) _targets.Remove(t);
        foreach (var s in open.Where(s => _targets.All(t => t.Session != s)))
        {
            var t = new SessionTick(s) { IsChecked = s == _vm };
            t.PropertyChanged += (_, _) => UpdateSendLabel();
            _targets.Add(t);
        }
        UpdateSendLabel();
    }

    private void UpdateSendLabel()
    {
        var n = _targets.Count(t => t.IsChecked);
        _sendLabel.Text = _snippetList.SelectedItem is not Entry sel ? "Send"
            : n == 0 ? "Tick a session"
            : $"Send \"{sel.Name}\" to {n} session{(n == 1 ? "" : "s")}";
    }

    private void SendSelected(bool onlyHere)
    {
        if (_snippetList.SelectedItem is not Entry sel || sel.Snippet is null) return;
        List<SshSessionViewModel> targets = onlyHere ? [_vm] : _targets.Where(t => t.IsChecked).Select(t => t.Session).ToList();
        if (targets.Count == 0) { _snippetStatus.Text = "Tick at least one session under Send to."; return; }
        var toSend = sel;
        if (_pressEnter.IsChecked == true && !sel.Snippet.PressEnter)
        {
            toSend = EntryStore.Clone(sel);
            toSend.Snippet!.PressEnter = true;
        }
        var sent = _main.SendSnippet(toSend, targets);
        var missed = targets.Count - sent;
        _snippetStatus.Text = $"Sent \"{sel.Name}\" to {string.Join(", ", targets.Where(t => t.IsConnected).Select(t => t.Title))}"
            + (missed > 0 ? $" ({missed} not connected)" : "");
        if (onlyHere) _term.FocusTerminal();
    }

    private async Task NewSnippetAsync()
    {
        EnsureSnippets();
        var group = (_snippetList.SelectedItem as Entry)?.Snippet?.Group;
        await EditSnippetAsync(new Entry { Kind = EntryKind.Snippet, Snippet = new SnippetData { Group = group } });
    }

    private async Task EditSelectedAsync()
    {
        if (_snippetList.SelectedItem is Entry sel) await EditSnippetAsync(EntryStore.Clone(sel));
    }

    private async Task DuplicateSelectedAsync()
    {
        if (_snippetList.SelectedItem is not Entry sel) return;
        var copy = EntryStore.Clone(sel);
        copy.Id = Guid.NewGuid();
        copy.Revision = 0;
        copy.Name += " (copy)";
        await EditSnippetAsync(copy);
    }

    private async Task EditSnippetAsync(Entry snippet)
    {
        var groups = _main.Snippets.Select(s => s.Snippet?.Group).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g).ToList();
        var dlg = new SnippetEditorWindow(snippet, groups);
        if (Dialogs.RunModal<bool?>(dlg, TopLevel.GetTopLevel(this) as Window) != true) return;
        if (dlg.DeleteRequested) { await _main.DeleteSnippetAsync(snippet); return; }
        if (await _main.SaveSnippetAsync(snippet))
        {
            _selectedSnippet = snippet.Id;
            RefreshCategories();
            RefreshSnippetList();
        }
    }

    private async Task DeleteSelectedAsync()
    {
        if (_snippetList.SelectedItem is not Entry sel) return;
        if (Dialogs.Confirm($"Delete snippet \"{sel.Name}\"?", "", "Delete", TopLevel.GetTopLevel(this) as Window))
            await _main.DeleteSnippetAsync(sel);
    }

    private void ShowSnippetMore(Control anchor)
    {
        EnsureSnippets();
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var builtIn = new MenuItem { Header = "Add missing built-in snippets" };
        builtIn.Click += async (_, _) =>
        {
            var n = await _main.AddBuiltInSnippetsAsync();
            _snippetStatus.Text = n == 0 ? "All built-in snippets are already there." : $"Added {n} built-in snippet{(n == 1 ? "" : "s")}.";
        };
        var all = new MenuItem { Header = "Tick all sessions" };
        all.Click += (_, _) => { foreach (var t in _targets) t.IsChecked = true; UpdateSendLabel(); };
        var none = new MenuItem { Header = "Only this session" };
        none.Click += (_, _) => { foreach (var t in _targets) t.IsChecked = t.Session == _vm; UpdateSendLabel(); };
        menu.Items.Add(builtIn);
        menu.Items.Add(new Separator());
        menu.Items.Add(all);
        menu.Items.Add(none);
        menu.ShowAt(anchor);
    }

    // ================= Broadcast =================

    private void BuildBroadcastBar()
    {
        var warn = AvaloniaThemes.GetBrush("Warn");
        _broadcastBar.Background = new SolidColorBrush(Color.Parse("#2A2214"));
        _broadcastBar.BorderBrush = new SolidColorBrush(Color.Parse("#5A4522"));
        _broadcastLabel.Foreground = warn;
        var all = new Button { Content = "All SSH tabs", Margin = new Thickness(6, 0, 0, 0) };
        ToolTip.SetTip(all, "Add every open SSH tab");
        all.Click += (_, _) => _main.AddAllToBroadcast();
        var stop = new Button { Content = "Stop", Margin = new Thickness(6, 0, 0, 0), Foreground = warn };
        ToolTip.SetTip(stop, "Stop broadcasting (Ctrl+Shift+M, or Esc twice in the terminal)");
        stop.Click += (_, _) => _main.StopBroadcast();
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(all); right.Children.Add(stop);
        var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = warn, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
        _broadcastList.ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel());
        _broadcastList.ItemTemplate = TickTemplate(accent: false);
        _broadcastList.ItemsSource = _btargets;
        var d = new DockPanel();
        DockPanel.SetDock(right, Dock.Right); DockPanel.SetDock(dot, Dock.Left); DockPanel.SetDock(_broadcastLabel, Dock.Left);
        d.Children.Add(right); d.Children.Add(dot); d.Children.Add(_broadcastLabel); d.Children.Add(_broadcastList);
        _broadcastBar.Child = d;
    }

    private void OnBroadcastChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(RefreshBroadcast);

    private void OnSessionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() => { RefreshBroadcast(); if (_snippetsHooked) RefreshTargets(); });

    /// <summary>Bar shown while this tab is in the group; one tick box per open SSH tab.</summary>
    private void RefreshBroadcast()
    {
        if (_closed) return;
        var inGroup = _main.BroadcastOn && _main.InBroadcast(_vm);
        _broadcastBar.IsVisible = inGroup;
        _bsyncing = true;
        _broadcastToggle.IsChecked = inGroup;
        _bsyncing = false;
        _broadcastToggle.Foreground = AvaloniaThemes.GetBrush(inGroup ? "Warn" : "Muted");
        if (!inGroup) return;

        var open = _main.SshSessions.Where(s => s.Entry.Kind == EntryKind.Ssh).ToList();
        foreach (var t in _btargets.Where(t => !open.Contains(t.Session)).ToList()) _btargets.Remove(t);
        foreach (var s in open.Where(s => _btargets.All(t => t.Session != s)))
        {
            var t = new SessionTick(s);
            t.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SessionTick.IsChecked) && !t.Syncing) _main.SetInBroadcast(t.Session, t.IsChecked); };
            _btargets.Add(t);
        }
        foreach (var t in _btargets)
        {
            t.Syncing = true;
            t.IsChecked = _main.InBroadcast(t.Session);
            t.Syncing = false;
        }
        var n = _main.BroadcastTargets.Count;
        _broadcastLabel.Text = $"Broadcasting to {n} session{(n == 1 ? "" : "s")}";
    }

    private void ToggleBroadcast()
    {
        if (!_broadcastToggle.IsVisible) return;
        if (_main.BroadcastOn && _main.InBroadcast(_vm)) _main.StopBroadcast();
        else _main.StartBroadcast(_vm);
    }

    /// <summary>
    /// Keys and pastes from the terminal. While broadcasting they go to every session in the group (this one included);
    /// a paste of several lines into several sessions asks first. Esc twice within half a second stops broadcasting.
    /// </summary>
    private void SendInput(string data)
    {
        if (_vm.InputLocked) return;
        if (!_main.BroadcastOn || !_main.InBroadcast(_vm)) { _term.SendRaw(data); return; }
        if (data == "\x1b")
        {
            var now = DateTime.UtcNow;
            if ((now - _lastEsc).TotalMilliseconds < 500) { _lastEsc = default; _main.StopBroadcast(); _term.SendRaw(data); return; }
            _lastEsc = now;
        }
        var targets = _main.BroadcastTargets;
        var lines = data.Split('\r', StringSplitOptions.RemoveEmptyEntries).Length;
        if (targets.Count > 1 && data.Length > 1 && lines > 1)
        {
            var preview = string.Join("\n", data.Split('\r').Take(6)) + (lines > 6 ? "\n…" : "");
            if (!Dialogs.Confirm($"Paste {lines} lines into {targets.Count} sessions?", preview, "Paste to all", TopLevel.GetTopLevel(this) as Window)) return;
        }
        _main.BroadcastInput(_vm, data);
    }

    // ================= Terminal look =================

    private void ShowLookMenu()
    {
        var prefs = TerminalPrefs.Load();
        var menu = new MenuFlyout { Placement = PlacementMode.LeftEdgeAlignedTop };
        MenuItem Sub(string header, IEnumerable<(string Label, bool On, Action Click)> items)
        {
            var m = new MenuItem { Header = header };
            foreach (var (label, on, click) in items)
            {
                var i = new MenuItem { Header = label, ToggleType = MenuItemToggleType.CheckBox, IsChecked = on };
                i.Click += (_, _) => click();
                m.Items.Add(i);
            }
            return m;
        }
        var theme = prefs["theme"]?.ToString();
        var font = prefs["fontFamily"]?.ToString();
        var size = (int?)prefs["fontSize"] ?? 13;
        var scroll = (int?)prefs["scrollback"] ?? 10000;
        menu.Items.Add(Sub("Theme", TerminalPrefs.Themes.Select(t => (t, t == theme, (Action)(() => TerminalPrefs.Set("theme", t))))));
        menu.Items.Add(Sub("Font", TerminalPrefs.Fonts.Select(f => (f, f == font, (Action)(() => TerminalPrefs.Set("fontFamily", f))))));
        menu.Items.Add(Sub($"Font size ({size})", new[] { 10, 11, 12, 13, 14, 15, 16, 18, 20 }.Select(n => (n.ToString(), n == size, (Action)(() => TerminalPrefs.Set("fontSize", n))))));
        menu.Items.Add(Sub("Scrollback", TerminalPrefs.Scrollbacks.Select(n => ($"{n:N0} lines", n == scroll, (Action)(() => TerminalPrefs.Set("scrollback", n))))));
        var preset = TerminalPrefs.HighlightPreset;
        var changed = TerminalPrefs.HighlightOverrides().Count > 0;
        menu.Items.Add(Sub("Text highlighting", RemoteMan.Core.Terminal.TerminalHighlight.Presets.Select(p =>
            (p.Name == preset && changed ? p.Name + " (changed)" : p.Name, p.Name == preset,
             (Action)(() => TerminalPrefs.SetHighlight(p.Name, new Dictionary<string, bool>()))))));
        menu.Items.Add(new Separator());
        var find = new MenuItem { Header = "Find in scrollback", InputGesture = new KeyGesture(Key.F, KeyModifiers.Control | KeyModifiers.Shift) };
        find.Click += (_, _) => _term.Post(new { t = "find" });
        menu.Items.Add(find);
        var clear = new MenuItem { Header = "Clear scrollback" };
        clear.Click += (_, _) => _term.Post(new { t = "clear" });
        menu.Items.Add(clear);
        menu.ShowAt(_lookButton);
    }

    private void Close()
    {
        if (_closed) return;
        _closed = true;
        _main.BroadcastChanged -= OnBroadcastChanged;
        _main.Sessions.CollectionChanged -= OnSessionsChanged;
        if (_snippetsHooked) _main.SnippetsChanged -= OnSnippetsChanged;
        _main.SetInBroadcast(_vm, false);
        _transferCts?.Cancel();
        _sftp?.Dispose();
        _sftp = null;
    }
}
