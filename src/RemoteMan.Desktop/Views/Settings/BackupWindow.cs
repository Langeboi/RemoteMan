using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Core.Transfer;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Settings;

/// <summary>☰ > Export and backup: export to an encrypted .rmx file, automatic daily backups, and restore. Same as on Windows.</summary>
public sealed class BackupWindow : Window
{
    public sealed record Scope(Guid? FolderId, string Name) { public override string ToString() => Name; }

    private readonly MainViewModel _main;
    private ExportBundle? _opened;
    private static readonly FontFamily Mono = new("Cascadia Mono, DejaVu Sans Mono, Liberation Mono, monospace");

    private readonly ListBox _sections = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0, 4) };
    private readonly Control _exportPage, _autoPage, _restorePage;
    private readonly Button _action = new() { Content = "Export", MinWidth = 76 };
    private readonly TextBlock _status = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    // export
    private readonly ComboBox _scope = new() { Margin = new Thickness(0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _exportSecrets = new() { IsChecked = true, Content = "Include passwords and keys" };
    private readonly CheckBox _exportSnippets = new() { IsChecked = true, Content = "Include snippets" };
    private readonly TextBox _exportPw1 = Pw(), _exportPw2 = Pw();
    private readonly TextBox _exportPath = new() { FontFamily = Mono, FontSize = 11 };

    // automatic backup
    private readonly CheckBox _autoEnabled = new() { Content = "Back up automatically once a day (checked at start and every hour)", Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBox _autoFolder = new() { FontFamily = Mono, FontSize = 11 };
    private readonly TextBox _autoKeep = new() { Width = 50 };
    private readonly TextBox _autoPw = Pw();
    private readonly TextBlock _autoPwState = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private readonly CheckBox _autoSecrets = new() { Content = "Include passwords and keys" };
    private readonly TextBlock _autoLast = new() { FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
    private readonly ItemsControl _backupList = new();

    // restore
    private readonly TextBox _restorePath = new() { FontFamily = Mono, FontSize = 11 };
    private readonly TextBox _restorePw = Pw();
    private readonly RadioButton _restoreAsCopy = new() { GroupName = "how", IsChecked = true, Margin = new Thickness(0, 3), Content = "Add into a new folder (safe: nothing existing is changed)" };
    private readonly RadioButton _restoreMerge = new() { GroupName = "how", Margin = new Thickness(0, 3), Content = "Merge: overwrite entries that still exist, bring deleted ones back" };
    private readonly TextBlock _restoreInfo = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };

    private static TextBox Pw() => new() { PasswordChar = '●', Margin = new Thickness(0, 2) };

    public BackupWindow() : this(null!) { }

    public BackupWindow(MainViewModel main, int section = 0)
    {
        _main = main;
        Title = "Export and backup";
        Width = 660; Height = 580; MinWidth = 560; MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var muted = AvaloniaThemes.GetBrush("Muted");
        var border = AvaloniaThemes.GetBrush("Border");
        foreach (var t in new[] { _autoPwState, _autoLast, _restoreInfo }) t.Foreground = muted;

        _exportPage = BuildExport();
        _autoPage = BuildAuto();
        _restorePage = BuildRestore();
        var pages = new Grid { Margin = new Thickness(12, 10) };
        pages.Children.Add(_exportPage); pages.Children.Add(_autoPage); pages.Children.Add(_restorePage);
        var scroll = new ScrollViewer { Content = pages, Background = AvaloniaThemes.GetBrush("Panel") };

        _sections.ItemsSource = new[] { "Export", "Automatic backup", "Restore" };
        _sections.SelectionChanged += (_, _) => OnSection();
        var left = new Border { Width = 140, BorderBrush = border, BorderThickness = new Thickness(0, 0, 1, 0), Background = AvaloniaThemes.GetBrush("Panel"), Child = _sections };
        DockPanel.SetDock(left, Dock.Left);

        _action.Classes.Add("accent");
        _action.Click += async (_, _) => await ActionAsync();
        var close = new Button { Content = "Close", MinWidth = 76, Margin = new Thickness(6, 0, 0, 0) };
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_action); buttons.Children.Add(close);
        _status.Foreground = AvaloniaThemes.GetBrush("Presence");
        var foot = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        foot.Children.Add(buttons); foot.Children.Add(_status);
        var footer = new Border { Background = AvaloniaThemes.GetBrush("Header"), BorderBrush = border, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8), Child = foot };
        DockPanel.SetDock(footer, Dock.Bottom);

        var root = new DockPanel();
        root.Children.Add(footer); root.Children.Add(left); root.Children.Add(scroll);
        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        if (main is null) return;
        var all = main.Store?.Entries.Where(e => !e.IsHidden).ToList() ?? new();
        var scopes = new List<Scope> { new(null, $"Everything ({all.Count(e => e.Kind != EntryKind.Folder)} entries)") };
        var sel = main.Selected?.Entry;
        var folderId = sel?.Kind == EntryKind.Folder ? sel.Id : sel?.ParentId;
        if (folderId is { } fid && main.Store?.Get(fid) is { } folder) scopes.Add(new(fid, $"Folder: {folder.Name}"));
        _scope.ItemsSource = scopes;
        _scope.SelectedIndex = 0;
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(docs)) docs = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _exportPath.Text = Path.Combine(docs, $"RemoteMan {DateTime.Now:yyyy-MM-dd}{ExportFile.Extension}");

        var b = main.Settings.Backup;
        _autoEnabled.IsChecked = b.Enabled;
        _autoFolder.Text = BackupService.Folder(b);
        _autoKeep.Text = b.Keep.ToString();
        _autoSecrets.IsChecked = b.IncludeSecrets;
        _autoPwState.Text = BackupService.LoadPassword() is null ? "not set" : "saved on this computer";
        _autoLast.Text = b.LastBackup is { } last ? $"Last backup {last.LocalDateTime:g}" : "No backup yet";
        RefreshBackups();
        _sections.SelectedIndex = section;
    }

    private static Border Group(string header, Control content) => new()
    {
        BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
        Padding = new Thickness(8, 6, 8, 8), Margin = new Thickness(0, 0, 0, 10),
        Child = new StackPanel { Children = { new TextBlock { Text = header, Foreground = AvaloniaThemes.GetBrush("Muted"), FontSize = 11, Margin = new Thickness(0, 0, 0, 4) }, content } },
    };

    private static TextBlock Label(string text) => new() { Text = text, Foreground = AvaloniaThemes.GetBrush("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 8, 3) };

    private static Grid Form(params (string? Label, Control Control)[] rows)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*") };
        for (var i = 0; i < rows.Length; i++)
        {
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            if (rows[i].Label is { } l) { var t = Label(l); Grid.SetRow(t, i); g.Children.Add(t); }
            Grid.SetRow(rows[i].Control, i); Grid.SetColumn(rows[i].Control, 1);
            g.Children.Add(rows[i].Control);
        }
        return g;
    }

    private static DockPanel WithBrowse(TextBox box, Func<Task> browse)
    {
        var b = new Button { Content = "Browse…", Margin = new Thickness(6, 0, 0, 0) };
        b.Click += async (_, _) => await browse();
        var d = new DockPanel { Margin = new Thickness(0, 2) };
        DockPanel.SetDock(b, Dock.Right);
        d.Children.Add(b); d.Children.Add(box);
        return d;
    }

    private Control BuildExport()
    {
        var p = new StackPanel();
        p.Children.Add(Group("What", Form(("Entries", _scope), (null, _exportSecrets), (null, _exportSnippets))));
        p.Children.Add(Group("Protect with a password", Form(("Password", _exportPw1), ("Repeat", _exportPw2),
            (null, new TextBlock
            {
                Foreground = AvaloniaThemes.GetBrush("Muted"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
                Text = "AES-256-GCM with a key from the password (PBKDF2-SHA256, 600,000 rounds). Opens on any computer with the password, into any data source. A lost password means a lost file.",
            }))));
        p.Children.Add(Form(("Save as", WithBrowse(_exportPath, BrowseExportAsync))));
        return p;
    }

    private Control BuildAuto()
    {
        var p = new StackPanel { IsVisible = false };
        p.Children.Add(_autoEnabled);
        var keepRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
        keepRow.Children.Add(_autoKeep);
        keepRow.Children.Add(new TextBlock { Text = "newest backups", Foreground = AvaloniaThemes.GetBrush("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        var pwRow = new DockPanel { Margin = new Thickness(0, 2) };
        DockPanel.SetDock(_autoPwState, Dock.Right);
        ToolTip.SetTip(_autoPw, "Leave empty to keep the saved password");
        pwRow.Children.Add(_autoPwState); pwRow.Children.Add(_autoPw);
        p.Children.Add(Group("Settings", Form(("Folder", WithBrowse(_autoFolder, BrowseFolderAsync)), ("Keep", keepRow), ("Password", pwRow), (null, _autoSecrets), (null, _autoLast))));

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,70,86"), Height = 22, Margin = new Thickness(6, 0) };
        var h1 = new TextBlock { Text = "Backup", Foreground = AvaloniaThemes.GetBrush("Muted"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var h2 = new TextBlock { Text = "Size", Foreground = AvaloniaThemes.GetBrush("Muted"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(h2, 1);
        head.Children.Add(h1); head.Children.Add(h2);
        _backupList.ItemTemplate = new FuncDataTemplate<BackupService.BackupFile>((f, _) =>
        {
            if (f is null) return new Panel();
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,70,86"), Height = 26, Margin = new Thickness(6, 0) };
            var t = new TextBlock { FontFamily = Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            t.Inlines = new Avalonia.Controls.Documents.InlineCollection
            {
                new Avalonia.Controls.Documents.Run(f.WhenText + "  "),
                new Avalonia.Controls.Documents.Run(f.Source) { Foreground = AvaloniaThemes.GetBrush("Muted") },
            };
            g.Children.Add(t);
            var size = new TextBlock { Text = f.SizeText, Foreground = AvaloniaThemes.GetBrush("Muted"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(size, 1); g.Children.Add(size);
            var restore = new Button { Content = "Restore…", FontSize = 11, Padding = new Thickness(8, 1), VerticalAlignment = VerticalAlignment.Center };
            restore.Click += (_, _) => PickBackup(f);
            Grid.SetColumn(restore, 2); g.Children.Add(restore);
            return g;
        }, false);
        var list = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        list.Children.Add(head);
        list.Children.Add(new ScrollViewer { MaxHeight = 160, Content = _backupList });
        p.Children.Add(new Border { CornerRadius = new CornerRadius(3), BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(1), Background = AvaloniaThemes.GetBrush("Bg"), Child = list });
        return p;
    }

    private Control BuildRestore()
    {
        var p = new StackPanel { IsVisible = false };
        p.Children.Add(new TextBlock { Text = "Open an .rmx export or backup.", Margin = new Thickness(0, 0, 0, 6) });
        var pathRow = WithBrowse(_restorePath, BrowseRestoreAsync);
        pathRow.Margin = new Thickness(0, 0, 0, 6);
        p.Children.Add(pathRow);
        var open = new Button { Content = "Open", Margin = new Thickness(6, 0, 0, 0) };
        open.Click += async (_, _) => await OpenRestoreAsync();
        _restorePw.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await OpenRestoreAsync(); } };
        var pwRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var l = Label("Password"); l.Width = 90;
        DockPanel.SetDock(l, Dock.Left); DockPanel.SetDock(open, Dock.Right);
        pwRow.Children.Add(l); pwRow.Children.Add(open); pwRow.Children.Add(_restorePw);
        p.Children.Add(pwRow);
        var how = new StackPanel();
        how.Children.Add(_restoreAsCopy); how.Children.Add(_restoreMerge);
        p.Children.Add(Group("How", how));
        p.Children.Add(_restoreInfo);
        return p;
    }

    private void OnSection()
    {
        var i = _sections.SelectedIndex;
        _exportPage.IsVisible = i == 0;
        _autoPage.IsVisible = i == 1;
        _restorePage.IsVisible = i == 2;
        _action.Content = i switch { 0 => "Export", 1 => "Save and back up now", _ => "Restore" };
        _status.Text = "";
    }

    private async Task ActionAsync()
    {
        _action.IsEnabled = false;
        try
        {
            switch (_sections.SelectedIndex)
            {
                case 0: await ExportAsync(); break;
                case 1: await BackupNowAsync(); break;
                default: await RestoreAsync(); break;
            }
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _action.IsEnabled = true; }
    }

    private async Task BrowseExportAsync()
    {
        var path = (_exportPath.Text ?? "").Trim();
        var opts = new FilePickerSaveOptions
        {
            Title = "Export to", SuggestedFileName = Path.GetFileName(path), DefaultExtension = ExportFile.Extension.TrimStart('.'),
            FileTypeChoices = [new FilePickerFileType("RemoteMan export") { Patterns = ["*" + ExportFile.Extension] }],
        };
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir && Directory.Exists(dir))
            opts.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(new Uri(dir));
        var file = await StorageProvider.SaveFilePickerAsync(opts);
        if (file?.TryGetLocalPath() is { } p) _exportPath.Text = p;
    }

    private async Task ExportAsync()
    {
        if (_main.Store is not { } store) return;
        var pw1 = _exportPw1.Text ?? "";
        if (pw1.Length < 8) { _status.Text = "Use a password of at least 8 characters."; _exportPw1.Focus(); return; }
        if (pw1 != _exportPw2.Text) { _status.Text = "The passwords don't match."; _exportPw2.Focus(); return; }
        var path = (_exportPath.Text ?? "").Trim();
        if (path.Length == 0) { await BrowseExportAsync(); path = (_exportPath.Text ?? "").Trim(); if (path.Length == 0) return; }
        if (!path.EndsWith(ExportFile.Extension, StringComparison.OrdinalIgnoreCase)) path += ExportFile.Extension;

        var options = new ExportOptions
        {
            IncludeSecrets = _exportSecrets.IsChecked == true,
            IncludeSnippets = _exportSnippets.IsChecked == true,
            RootFolderId = (_scope.SelectedItem as Scope)?.FolderId,
        };
        _status.Text = "Encrypting…";
        var snapshot = store.Entries.Select(EntryStore.Clone).ToList();
        var protector = _main.Protector;
        var bundle = await Task.Run(() => ExportFile.CreateBundle(snapshot, protector, options, store.User, store.Machine));
        await ExportFile.WriteFileAsync(path, bundle, pw1);
        _status.Text = $"Exported {bundle.Entries.Count(x => x.Kind != EntryKind.Folder)} entries to {Path.GetFileName(path)}";
    }

    private async Task BrowseFolderAsync()
    {
        var opts = new FolderPickerOpenOptions { Title = "Backup folder" };
        if (Directory.Exists(_autoFolder.Text)) opts.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(new Uri(Path.GetFullPath(_autoFolder.Text!)));
        var picked = await StorageProvider.OpenFolderPickerAsync(opts);
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } p) _autoFolder.Text = p;
    }

    private bool SaveAutoSettings()
    {
        var b = _main.Settings.Backup;
        if (!int.TryParse(_autoKeep.Text, out var keep) || keep < 1) { _status.Text = "Keep at least 1 backup."; _autoKeep.Focus(); return false; }
        var pw = _autoPw.Text ?? "";
        if (pw.Length > 0)
        {
            if (pw.Length < 8) { _status.Text = "Use a password of at least 8 characters."; _autoPw.Focus(); return false; }
            BackupService.SavePassword(pw);
            _autoPw.Text = "";
            _autoPwState.Text = "saved on this computer";
        }
        if (_autoEnabled.IsChecked == true && BackupService.LoadPassword() is null) { _status.Text = "Set a backup password first."; _autoPw.Focus(); return false; }
        b.Enabled = _autoEnabled.IsChecked == true;
        var f = (_autoFolder.Text ?? "").Trim();
        b.Folder = f.Length == 0 || string.Equals(Path.GetFullPath(f), BackupService.DefaultFolder, StringComparison.Ordinal) ? null : f;
        b.Keep = keep;
        b.IncludeSecrets = _autoSecrets.IsChecked == true;
        _main.Settings.Save();
        return true;
    }

    private async Task BackupNowAsync()
    {
        if (!SaveAutoSettings() || _main.Store is not { } store) return;
        if (BackupService.LoadPassword() is not { } pw) { _status.Text = "Set a backup password first."; _autoPw.Focus(); return; }
        _status.Text = "Backing up…";
        var file = await BackupService.RunAsync(_main.Settings, store, _main.Protector, pw);
        _autoLast.Text = $"Last backup {DateTime.Now:g}";
        _status.Text = $"Saved {Path.GetFileName(file)}";
        RefreshBackups();
    }

    private void RefreshBackups() => _backupList.ItemsSource = BackupService.List(_main.Settings.Backup);

    private void PickBackup(BackupService.BackupFile f)
    {
        _restorePath.Text = f.Path;
        _opened = null;
        _restoreInfo.Text = "";
        _sections.SelectedIndex = 2;
        if (BackupService.LoadPassword() is { } pw) _restorePw.Text = pw;
        _restorePw.Focus();
    }

    private async Task BrowseRestoreAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open an export or backup",
            FileTypeFilter = [new FilePickerFileType("RemoteMan export") { Patterns = ["*" + ExportFile.Extension] }, new FilePickerFileType("All files") { Patterns = ["*"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } p) return;
        _restorePath.Text = p;
        _opened = null;
        _restoreInfo.Text = "";
    }

    private async Task<bool> OpenRestoreAsync()
    {
        var path = (_restorePath.Text ?? "").Trim();
        if (!File.Exists(path)) { _status.Text = "Pick an .rmx file."; return false; }
        var pw = _restorePw.Text ?? "";
        _status.Text = "Opening…";
        try { _opened = await Task.Run(() => ExportFile.ReadFile(path, pw)); }
        catch (Exception ex) when (ex is WrongPasswordException or InvalidDataException or IOException or FormatException)
        {
            _opened = null;
            _status.Text = ex.Message;
            _restoreInfo.Text = "";
            return false;
        }
        var b = _opened;
        _restoreInfo.Text = $"Contains {b.Entries.Count(x => x.Kind is not (EntryKind.Folder or EntryKind.Credential or EntryKind.Snippet))} connections, " +
                            $"{b.Count(EntryKind.Credential)} credentials, {b.Count(EntryKind.Folder)} folders and {b.Count(EntryKind.Snippet)} snippets" +
                            (b.IncludesSecrets ? ", with passwords" : ", without passwords") +
                            $". Made {b.CreatedAt.LocalDateTime:g}" + (b.CreatedBy is { } by ? $" by {by}" : "") + (b.Machine is { } m ? $" on {m}" : "") + ".";
        _status.Text = "";
        return true;
    }

    private async Task RestoreAsync()
    {
        if (_main.Store is not { } store || _main.Protector is not { } protector) return;
        if (!store.IsOnline) { _status.Text = "Offline: restore needs the database. Try again when it's back."; return; }
        if (_opened is null && !await OpenRestoreAsync()) return;
        var bundle = _opened!;
        var items = ImportPlanner.FromBundle(bundle).Items;

        if (_restoreMerge.IsChecked == true)
        {
            var overwrite = items.Count(i => store.Get(i.Entry.Id) is not null);
            if (!Dialogs.Confirm($"Merge {items.Count} entries?", $"{overwrite} existing entr{(overwrite == 1 ? "y" : "ies")} will be overwritten with the backed-up version.", "Merge", this)) return;
            var plan = await Task.Run(() => ImportPlanner.Plan(items, store.Entries.ToList(), protector, ImportMode.Merge));
            var n = await _main.SaveImportedAsync(plan, new Progress<int>(i => _status.Text = $"Restoring {i} of {plan.Count}…"));
            _status.Text = $"Restored {n} entries";
        }
        else
        {
            var folder = new Entry { Kind = EntryKind.Folder, Name = $"Restored {bundle.CreatedAt.LocalDateTime:yyyy-MM-dd HH.mm}" };
            await store.SaveAsync(folder);
            foreach (var i in items.Where(i => i.Entry.Kind == EntryKind.Snippet)) i.Entry.ParentId = null;
            var plan = await Task.Run(() => ImportPlanner.Plan(items, store.Entries.ToList(), protector, ImportMode.AddCopies, folder.Id, skipDuplicates: false));
            foreach (var s in plan.Where(x => x.Kind == EntryKind.Snippet)) s.ParentId = null;
            var have = store.Entries.Where(x => x.Kind == EntryKind.Snippet).Select(x => $"{x.Snippet?.Group}|{x.Name}|{x.Snippet?.Command}").ToHashSet();
            plan.RemoveAll(x => x.Kind == EntryKind.Snippet && have.Contains($"{x.Snippet?.Group}|{x.Name}|{x.Snippet?.Command}"));
            var n = await _main.SaveImportedAsync(plan, new Progress<int>(i => _status.Text = $"Restoring {i} of {plan.Count}…"));
            _status.Text = $"Restored {n} entries into \"{folder.Name}\"";
        }
    }
}
