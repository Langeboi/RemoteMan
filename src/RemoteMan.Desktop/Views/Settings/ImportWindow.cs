using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Import;
using RemoteMan.Core.Model;
using RemoteMan.Core.Transfer;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Settings;

/// <summary>One row of the import preview.</summary>
public sealed partial class ImportRow : ObservableObject
{
    private readonly Action<ImportRow, bool> _changed;

    public ImportRow(ImportItem item, Action<ImportRow, bool> changed)
    {
        Item = item;
        _changed = changed;
        _include = item.Include;
    }

    public ImportItem Item { get; }
    public string Kind => Item.Entry.Kind == EntryKind.Folder ? "DIR" : EntryNode.KindTagFor(Item.Entry.Kind);
    public string Name => Item.Entry.Name;
    public double Indent => Item.Depth * 14;
    public string Host => Item.Entry.Kind == EntryKind.Web ? Item.Entry.Web?.Url ?? "" : Item.Entry.Endpoints.FirstOrDefault()?.ToString() ?? "";
    public string Login { get; init; } = "";

    [ObservableProperty] private bool _include;
    partial void OnIncludeChanged(bool value)
    {
        Item.Include = value;
        _changed(this, value);
    }
}

/// <summary>
/// ☰ > Import: Devolutions RDM exports, .rdp files and PuTTY sessions (~/.putty/sessions on Linux, or a .reg export from
/// Windows), previewed with tick boxes and saved into a folder. Same as on Windows.
/// </summary>
public sealed class ImportWindow : Window
{
    public sealed record FolderChoice(Guid? Id, string Name) { public override string ToString() => Name; }

    private readonly MainViewModel _main;
    private ImportResult? _result;
    private List<ImportRow> _rows = new();
    private bool _cascading;
    private string[] _rdpFiles = [];
    private static readonly FontFamily Mono = new("Cascadia Mono, DejaVu Sans Mono, Liberation Mono, monospace");

    private readonly RadioButton _srcRdm, _srcRdp, _srcPutty;
    /// <summary>The card picked last (checking a radio button fires before the old one unchecks).</summary>
    private RadioButton? _source;
    private readonly TextBlock _fileLabel = new() { Width = 56, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _browse = new() { Content = "Browse…", Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBox _file = new() { IsReadOnly = true, FontFamily = Mono, FontSize = 11 };
    private readonly ComboBox _target = new() { Margin = new Thickness(0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _skipDupes = new() { IsChecked = true, Content = "Skip entries that already exist (same name and host in the same folder)" };
    private readonly TextBlock _notes = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxHeight = 64 };
    private readonly CheckBox _all = new() { IsChecked = true, VerticalAlignment = VerticalAlignment.Center, MinHeight = 0, MinWidth = 0, Padding = new Thickness(0) };
    private readonly ListBox _preview = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly Button _import = new() { Content = "Import", MinWidth = 76, IsEnabled = false };
    private readonly TextBlock _summary = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    public ImportWindow() : this(null!) { }

    /// <param name="source">Which source card to start on: "rdm", "rdp" or "putty".</param>
    public ImportWindow(MainViewModel main, string? source = null)
    {
        _main = main;
        Title = "Import connections";
        Width = 680; Height = 580; MinWidth = 560; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var muted = AvaloniaThemes.GetBrush("Muted");
        var border = AvaloniaThemes.GetBrush("Border");

        RadioButton Card(string title, string sub)
        {
            var s = new StackPanel();
            s.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = AvaloniaThemes.GetBrush("TextStrong") });
            s.Children.Add(new TextBlock { Text = sub, Foreground = muted, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
            var rb = new RadioButton { GroupName = "src", Content = s, Margin = new Thickness(0, 0, 6, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
            rb.Classes.Add("segment");
            rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true) { _source = rb; OnSourceChanged(); } };
            return rb;
        }
        _srcRdm = Card("Devolutions RDM", ".rdm or .json export");
        _srcRdp = Card(".rdp files", "one or many");
        _srcPutty = Card("PuTTY", "saved sessions here, or a .reg file");
        var cards = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, -6, 10) };
        cards.Children.Add(_srcRdm); cards.Children.Add(_srcRdp); cards.Children.Add(_srcPutty);
        DockPanel.SetDock(cards, Dock.Top);

        _fileLabel.Foreground = muted;
        _browse.Click += async (_, _) => await BrowseAsync();
        var fileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(_fileLabel, Dock.Left); DockPanel.SetDock(_browse, Dock.Right);
        fileRow.Children.Add(_fileLabel); fileRow.Children.Add(_browse); fileRow.Children.Add(_file);
        DockPanel.SetDock(fileRow, Dock.Top);

        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        var into = new TextBlock { Text = "Into folder", Foreground = muted, VerticalAlignment = VerticalAlignment.Center };
        bottom.Children.Add(into);
        Grid.SetColumn(_target, 1); bottom.Children.Add(_target);
        Grid.SetRow(_skipDupes, 1); Grid.SetColumn(_skipDupes, 1); bottom.Children.Add(_skipDupes);
        _notes.Foreground = muted;
        Grid.SetRow(_notes, 2); Grid.SetColumnSpan(_notes, 2); bottom.Children.Add(_notes);
        DockPanel.SetDock(bottom, Dock.Bottom);

        const string cols = "22,38,*,170,110";
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions(cols), Height = 22, Margin = new Thickness(6, 0) };
        _all.IsCheckedChanged += (_, _) => ToggleAll();
        Avalonia.Automation.AutomationProperties.SetName(_all, "Include all");
        head.Children.Add(_all);
        void H(string t, int c) { var tb = new TextBlock { Text = t, Foreground = muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(tb, c); head.Children.Add(tb); }
        H("Type", 1); H("Name", 2); H("Host", 3); H("Login", 4);
        DockPanel.SetDock(head, Dock.Top);
        _preview.Classes.Add("compact");
        _preview.ItemTemplate = new FuncDataTemplate<ImportRow>((r, _) =>
        {
            if (r is null) return new Panel();
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions(cols), Height = 21 };
            var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center, MinHeight = 0, MinWidth = 0, Padding = new Thickness(0) };
            cb.Bind(ToggleButton.IsCheckedProperty, new Avalonia.Data.Binding(nameof(ImportRow.Include)) { Mode = Avalonia.Data.BindingMode.TwoWay });
            g.Children.Add(cb);
            var kind = new Border
            {
                CornerRadius = new CornerRadius(3), BorderBrush = AvaloniaThemes.GetBrush("ButtonBorder"), BorderThickness = new Thickness(1), Width = 28,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = r.Kind, FontFamily = Mono, FontSize = 9, Foreground = muted, HorizontalAlignment = HorizontalAlignment.Center },
            };
            Grid.SetColumn(kind, 1); g.Children.Add(kind);
            var name = new TextBlock { Text = r.Name, Margin = new Thickness(r.Indent, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(name, 2); g.Children.Add(name);
            var host = new TextBlock { Text = r.Host, FontFamily = Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(host, 3); g.Children.Add(host);
            var login = new TextBlock { Text = r.Login, Foreground = muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(login, 4); g.Children.Add(login);
            return g;
        }, false);
        var table = new DockPanel();
        table.Children.Add(head); table.Children.Add(_preview);
        var tableBorder = new Border { CornerRadius = new CornerRadius(3), BorderBrush = border, BorderThickness = new Thickness(1), Background = AvaloniaThemes.GetBrush("Bg"), Child = table };

        var body = new DockPanel { Margin = new Thickness(12, 10) };
        body.Children.Add(cards); body.Children.Add(fileRow); body.Children.Add(bottom); body.Children.Add(tableBorder);

        _import.Classes.Add("accent");
        _import.Click += async (_, _) => await ImportAsync();
        var cancel = new Button { Content = "Cancel", MinWidth = 76, Margin = new Thickness(6, 0, 0, 0) };
        cancel.Click += (_, _) => Close(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_import); buttons.Children.Add(cancel);
        _summary.Foreground = muted;
        var footRow = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        footRow.Children.Add(buttons); footRow.Children.Add(_summary);
        var footer = new Border { Background = AvaloniaThemes.GetBrush("Header"), BorderBrush = border, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8), Child = footRow };
        DockPanel.SetDock(footer, Dock.Bottom);
        var root = new DockPanel { Background = AvaloniaThemes.GetBrush("Panel") };
        root.Children.Add(footer); root.Children.Add(body);
        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };

        if (main is null) return;
        var folders = new List<FolderChoice> { new(null, "(top level)") };
        if (main.Store is { } store)
        {
            var all = store.Entries.Where(e => e.Kind == EntryKind.Folder).ToList();
            string PathOf(Entry f) => f.ParentId is { } p && all.FirstOrDefault(x => x.Id == p) is { } parent ? PathOf(parent) + " / " + f.Name : f.Name;
            folders.AddRange(all.Select(f => new FolderChoice(f.Id, PathOf(f))).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase));
        }
        _target.ItemsSource = folders;
        var sel = main.Selected?.Entry;
        var selFolder = sel?.Kind == EntryKind.Folder ? sel.Id : sel?.ParentId;
        _target.SelectedItem = folders.FirstOrDefault(f => f.Id == selFolder) ?? folders[0];

        (source switch { "rdp" => _srcRdp, "putty" => _srcPutty, _ => _srcRdm }).IsChecked = true;
    }

    private void OnSourceChanged()
    {
        _result = null;
        ShowRows();
        if (_source == _srcRdm)
        {
            _fileLabel.Text = "File"; _browse.Content = "Browse…"; _file.Text = "";
            _notes.Text = "Folders, RDP, SSH, web and VNC entries and credentials come across with hosts, ports and user names. " +
                          "Passwords come along only if the export holds them in clear text.";
        }
        else if (_source == _srcRdp)
        {
            _fileLabel.Text = "Files"; _browse.Content = "Add files…"; _file.Text = "";
            _rdpFiles = [];
            _notes.Text = "Reads address, port, gateway, user name and domain, screen size and drive/clipboard redirection. " +
                          "Saved passwords in .rdp files are locked to the Windows PC that saved them and are skipped.";
        }
        else
        {
            _fileLabel.Text = "From"; _browse.Content = "Load .reg…";
            _notes.Text = "SSH sessions with host, port, user name, startup command and the .ppk key (stored as a key credential). " +
                          "Reads PuTTY's saved sessions on this computer (~/.putty/sessions), or a .reg export from a Windows PC.";
            LoadPuttySessions();
        }
    }

    private async Task<IReadOnlyList<string>> PickAsync(string title, bool many, params (string Name, string[] Patterns)[] filters)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = many,
            FileTypeFilter = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns })
                .Append(new FilePickerFileType("All files") { Patterns = ["*"] }).ToList(),
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    private async Task BrowseAsync()
    {
        if (_source == _srcRdm)
        {
            var f = await PickAsync("Open an RDM export", false, ("RDM export", ["*.rdm", "*.json", "*.xml"]));
            if (f.Count == 0) return;
            _file.Text = f[0];
            Run(() => RdmImporter.Import(File.ReadAllText(f[0])));
        }
        else if (_source == _srcRdp)
        {
            var f = await PickAsync("Add .rdp files", true, ("Remote Desktop files", ["*.rdp"]));
            if (f.Count == 0) return;
            _rdpFiles = _rdpFiles.Concat(f).Distinct().ToArray();
            _file.Text = _rdpFiles.Length == 1 ? _rdpFiles[0] : $"{_rdpFiles.Length} files: {string.Join(", ", _rdpFiles.Select(Path.GetFileName))}";
            Run(() => RdpFileImporter.Import(_rdpFiles.Select(x => (Path.GetFileName(x), File.ReadAllText(x)))));
        }
        else
        {
            var f = await PickAsync("Open a PuTTY sessions .reg export", false, ("Registry export", ["*.reg"]));
            if (f.Count == 0) return;
            _file.Text = f[0];
            Run(() => PuttyImporter.Import(PuttyImporter.ParseRegFile(File.ReadAllText(f[0])), ReadKeyFile));
        }
    }

    /// <summary>PuTTY on Linux keeps each saved session as a file of key=value lines in ~/.putty/sessions (name URL-encoded).</summary>
    private void LoadPuttySessions()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".putty", "sessions");
        _file.Text = "~/.putty/sessions";
        Run(() =>
        {
            if (!Directory.Exists(dir)) throw new InvalidDataException("No PuTTY sessions are saved on this computer. Load a .reg export instead.");
            var sessions = Directory.GetFiles(dir).Select(path =>
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in File.ReadAllLines(path))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 0) values[line[..eq]] = line[(eq + 1)..];
                }
                return new PuttySession(Uri.UnescapeDataString(Path.GetFileName(path)), values);
            }).Where(s => !s.Name.Equals("Default Settings", StringComparison.OrdinalIgnoreCase)).ToList();
            if (sessions.Count == 0) throw new InvalidDataException("No PuTTY sessions are saved on this computer. Load a .reg export instead.");
            return PuttyImporter.Import(sessions, ReadKeyFile);
        });
    }

    private static string? ReadKeyFile(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Run(Func<ImportResult> read)
    {
        try
        {
            _result = read();
            ShowRows();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            _result = null;
            ShowRows();
            _summary.Text = ex.Message;
        }
    }

    private void ShowRows()
    {
        if (_result is null) { _rows = new(); _preview.ItemsSource = null; _import.IsEnabled = false; _summary.Text = ""; return; }
        var byId = _result.Items.ToDictionary(i => i.Entry.Id);
        string LoginOf(Entry e) =>
            e.Credential is { } c ? (c.Domain is { Length: > 0 } d ? $"{d}\\{c.UserName}" : c.UserName ?? "") :
            e.CredentialId is { } id && byId.TryGetValue(id, out var cred) ? cred.Entry.Name : "";
        _rows = _result.Items.Select(i => new ImportRow(i, OnRowChanged) { Login = LoginOf(i.Entry) }).ToList();
        _preview.ItemsSource = _rows;
        if (_result.Warnings.Count > 0) _notes.Text = string.Join("\n", _result.Warnings);
        UpdateSummary();
    }

    private void OnRowChanged(ImportRow row, bool include)
    {
        if (!_cascading && row.Item.Entry.Kind == EntryKind.Folder)
        {
            _cascading = true;
            var inside = new HashSet<Guid> { row.Item.Entry.Id };
            foreach (var r in _rows.SkipWhile(r => r != row).Skip(1))
            {
                if (r.Item.Entry.ParentId is not { } p || !inside.Contains(p)) continue;
                inside.Add(r.Item.Entry.Id);
                r.Include = include;
            }
            _cascading = false;
        }
        UpdateSummary();
    }

    private void ToggleAll()
    {
        _cascading = true;
        foreach (var r in _rows) r.Include = _all.IsChecked == true;
        _cascading = false;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var entries = _rows.Where(r => r.Item.Entry.Kind != EntryKind.Folder).ToList();
        var n = entries.Count(r => r.Include);
        if (_result is not null) _summary.Text = $"{n} of {entries.Count} selected";
        _import.Content = n == 1 ? "Import 1 entry" : $"Import {n} entries";
        _import.IsEnabled = _rows.Any(r => r.Include);
    }

    private async Task ImportAsync()
    {
        if (_result is null || _main.Store is not { } store || _main.Protector is not { } protector) return;
        if (!store.IsOnline) { _summary.Text = "Offline: import needs the database. Try again when it's back."; return; }
        _import.IsEnabled = false;
        var target = (_target.SelectedItem as FolderChoice)?.Id;
        var skipDupes = _skipDupes.IsChecked == true;
        var items = _result.Items;
        var existing = store.Entries.ToList();
        try
        {
            var plan = await Task.Run(() => ImportPlanner.Plan(items, existing, protector, ImportMode.AddCopies, target, skipDupes));
            var wanted = items.Count(i => i.Include);
            var saved = await _main.SaveImportedAsync(plan, new Progress<int>(n => _summary.Text = $"Saving {n} of {plan.Count}…"));
            var skipped = wanted - saved;
            _main.Message = $"Imported {saved} entr{(saved == 1 ? "y" : "ies")}" + (skipped > 0 ? $", {skipped} already there" : "");
            Close(true);
        }
        catch (Exception ex)
        {
            _summary.Text = $"Import stopped: {ex.Message}";
            _import.IsEnabled = true;
        }
    }
}
