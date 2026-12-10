using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.Core.Integrations.Oxidized;
using RemoteMan.Core.Integrations.Zabbix;
using RemoteMan.Core.Model;
using RemoteMan.Core.Storage;
using RemoteMan.Desktop.Platform;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace RemoteMan.Desktop.Views.Integrations;

internal static class Ui
{
    public static IBrush B(string key) => AvaloniaThemes.GetBrush(key);
    public static FontFamily Mono => (FontFamily?)Application.Current?.FindResource("MonoFont") ?? FontFamily.Default;

    public static TextBlock Muted(string text, double size = 12) => new() { Text = text, FontSize = size, Foreground = B("Muted"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    public static TextBlock Head(string text) => new() { Text = text, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = B("Muted") };

    public static Grid Cols(string cols, params (int Col, Control Child)[] cells)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions(cols) };
        foreach (var (c, child) in cells) { Grid.SetColumn(child, c); g.Children.Add(child); }
        return g;
    }

    /// <summary>Footer bar with a note on the left and buttons on the right.</summary>
    public static Border Footer(Control left, params Control[] buttons)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var b in buttons) p.Children.Add(b);
        DockPanel.SetDock(p, Dock.Right);
        var d = new DockPanel { Children = { p, left } };
        var f = new Border { Background = B("Header"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8), Child = d };
        DockPanel.SetDock(f, Dock.Bottom);
        return f;
    }

    public static Button Accent(string text) => new() { Content = text, MinWidth = 76, IsDefault = true, Classes = { "accent" } };
}

/// <summary>Pick the Oxidized device for an entry. Likely matches come first.</summary>
public sealed class OxidizedLinkWindow : Window
{
    public sealed record NodeRow(OxidizedNode Node, string Dot, string State, string Name, string Address, string Group, string Suggestion)
    {
        public bool HasSuggestion => Suggestion.Length > 0;
        public string SearchText => $"{Name} {Address} {Group} {Node.Model}";
    }

    private readonly List<NodeRow> _all;
    private readonly ListBox _list = new() { Margin = new Thickness(12, 0, 12, 12) };
    private readonly TextBox _search = new() { PlaceholderText = "Search devices by name, IP, model or group", Height = 28, Margin = new Thickness(12, 10, 12, 0) };
    private readonly TextBlock _current = new() { FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _unlink = new() { Content = "Unlink", MinWidth = 70, VerticalAlignment = VerticalAlignment.Center };
    private string? _chosen;

    /// <summary>The picked device's full name, or null to unlink.</summary>
    public string? ChosenNode => _chosen;

    public OxidizedLinkWindow(OxidizedSnapshot snapshot, Entry entry)
    {
        Title = "Link to Oxidized device";
        Width = 620; Height = 560; MinWidth = 460; MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _chosen = entry.OxidizedNode;

        var suggestions = snapshot.Matcher.Suggestions(entry).GroupBy(s => s.Node.FullName).ToDictionary(g => g.Key, g => g.First().Why);
        _all = snapshot.Nodes
            .Select(n => new NodeRow(n, n.IsOk ? "Ok" : n.IsFailing ? "Warn" : "Faint", $"Last backup: {n.StatusText}",
                n.Name + (string.IsNullOrEmpty(n.Model) ? "" : $"  ({n.Model})"), n.Ip ?? "", n.Group ?? "",
                suggestions.TryGetValue(n.FullName, out var why) ? $"Likely match: {why}" : ""))
            .OrderBy(r => r.HasSuggestion ? 0 : 1).ThenBy(r => r.Node.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var heading = new Border
        {
            Height = 28, Background = Ui.B("Header"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new TextBlock { Text = $"Link to Oxidized device: {entry.Name}", Margin = new Thickness(10, 0), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
        };
        DockPanel.SetDock(_unlink, Dock.Right);
        var currentBox = new Border
        {
            Margin = new Thickness(12, 10, 12, 0), Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(4),
            Background = Ui.B("Inset"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(1),
            Child = new DockPanel { Children = { _unlink, new StackPanel { Children = { new TextBlock { Text = "Linked Oxidized device", FontSize = 11, Foreground = Ui.B("Muted") }, _current } } } },
        };
        var head = Ui.Cols("22,*,130,130", (1, Ui.Head("DEVICE")), (2, Ui.Head("IP")), (3, Ui.Head("GROUP")));
        head.Margin = new Thickness(22, 10, 22, 4);
        AutomationProperties.SetName(_search, "Search Oxidized devices");
        AutomationProperties.SetName(_list, "Oxidized devices");
        _list.ItemTemplate = new FuncDataTemplate<NodeRow>((r, _) => r is null ? null : Row(r), false);
        _list.ItemsSource = _all;

        var ok = Ui.Accent("OK");
        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true };
        var footer = Ui.Footer(Ui.Muted("The link is saved on the entry, so everyone on this data source sees the same backups.", 11), ok, cancel);
        var root = new DockPanel { Background = Ui.B("Panel") };
        root.Children.Add(footer);
        foreach (var top in new Control[] { heading, currentBox, _search, head }) { DockPanel.SetDock(top, Dock.Top); root.Children.Add(top); }
        root.Children.Add(_list);
        Content = root;

        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is NodeRow r) { _chosen = r.Node.FullName; ShowCurrent(); } };
        _list.DoubleTapped += (_, _) => { if (_list.SelectedItem is NodeRow) Close(true); };
        _search.TextChanged += (_, _) =>
        {
            var q = (_search.Text ?? "").Trim();
            _list.ItemsSource = q.Length == 0 ? _all : _all.Where(r => r.SearchText.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        };
        _unlink.Click += (_, _) => { _chosen = null; _list.SelectedItem = null; ShowCurrent(); };
        ok.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };

        var current = _all.FirstOrDefault(r => r.Node.FullName == _chosen);
        if (current is not null) { _list.SelectedItem = current; _list.ScrollIntoView(current); }
        ShowCurrent();
        Opened += (_, _) => _search.Focus();
    }

    private static Control Row(NodeRow r)
    {
        var dot = new Ellipse { Width = 7, Height = 7, Fill = Ui.B(r.Dot), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(dot, r.State);
        var names = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        names.Children.Add(new TextBlock { Text = r.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        if (r.HasSuggestion) names.Children.Add(new TextBlock { Text = r.Suggestion, FontSize = 10, Foreground = Ui.B("Link") });
        var g = Ui.Cols("22,*,130,130", (0, dot), (1, names),
            (2, new TextBlock { Text = r.Address, FontFamily = Ui.Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }),
            (3, Ui.Muted(r.Group)));
        g.Margin = new Thickness(0, 3);
        return g;
    }

    private void ShowCurrent()
    {
        var r = _all.FirstOrDefault(x => x.Node.FullName == _chosen);
        _current.Text = r is null ? (_chosen is null ? "Not linked. Pick a device below." : $"{_chosen} (no longer in Oxidized)") : r.Node.FullName;
        _current.Foreground = Ui.B(r is null ? "Faint" : "Text");
        _unlink.IsEnabled = _chosen is not null;
    }
}

/// <summary>Choose Zabbix hosts to turn into entries. Hosts that already have an entry just get linked.</summary>
public sealed class ZabbixImportWindow : Window
{
    private const string AllGroups = "All groups";

    private sealed class Row
    {
        public Row(ZabbixImportCandidate c, bool selected)
        {
            Candidate = c;
            Kind = c.Kind;
            Selected = selected && c.Existing is null;
        }

        public ZabbixImportCandidate Candidate { get; }
        public bool Selected { get; set; }
        public EntryKind Kind { get; set; }
        public bool CanSelect => Candidate.Existing is null;
        public CheckBox? Box { get; set; }
        public string Hint => Candidate.Existing is { } e
            ? $"Already in RemoteMan as \"{e.Name}\"" + (e.ZabbixHostId == Candidate.Host.HostId ? "" : ", will be linked")
            : Candidate.Host.Templates.Count > 0 ? string.Join(", ", Candidate.Host.Templates) : "No templates";
    }

    private static readonly EntryKind[] Kinds = [EntryKind.Rdp, EntryKind.Ssh, EntryKind.Web, EntryKind.Vnc];

    private readonly ZabbixSnapshot _snapshot;
    private readonly EntryStore _store;
    private readonly Guid? _parent;
    private List<Row> _rows = new();
    private readonly HashSet<string> _deselected = new();
    private readonly Dictionary<string, EntryKind> _kinds = new();
    private readonly ComboBox _address = new() { Width = 260, Margin = new Thickness(0, 2), ItemsSource = new[] { "Zabbix interface IP or DNS", "Zabbix host name" }, SelectedIndex = 0 };
    private readonly ComboBox _folders = new() { Width = 260, Margin = new Thickness(0, 2), ItemsSource = new[] { "A folder per Zabbix host group", "One folder: \"Imported from Zabbix\"" }, SelectedIndex = 0 };
    private readonly ComboBox _group = new() { Width = 220 };
    private readonly CheckBox _hideExisting = new() { Content = "Hide hosts that already have an entry", Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
    private readonly ListBox _list = new() { Margin = new Thickness(12, 0, 12, 12), SelectionMode = SelectionMode.Single };
    private readonly TextBlock _summary = Ui.Muted("");
    private readonly Button _import = Ui.Accent("Import");
    private bool _ready;

    public ZabbixImportPlan? Plan { get; private set; }

    public ZabbixImportWindow(ZabbixSnapshot snapshot, EntryStore store, string zabbixUrl, Guid? parentFolder)
    {
        _snapshot = snapshot;
        _store = store;
        _parent = parentFolder;
        Title = "Import from Zabbix";
        Width = 800; Height = 620; MinWidth = 560; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var source = Ui.Muted($"{TryHost(zabbixUrl)} · {snapshot.Hosts.Count(h => h.Enabled)} hosts", 11);
        DockPanel.SetDock(source, Dock.Right);
        var header = new Border
        {
            Height = 28, Background = Ui.B("Header"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel { Margin = new Thickness(10, 0), Children = { source, new TextBlock { Text = "Import from Zabbix", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } } },
        };
        DockPanel.SetDock(header, Dock.Top);

        _import.MinWidth = 96;
        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true };
        var footer = Ui.Footer(_summary, _import, cancel);

        var opts = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        void Opt(int row, string label, Control c)
        {
            var l = Ui.Muted(label);
            Grid.SetRow(l, row); Grid.SetRow(c, row); Grid.SetColumn(c, 1);
            opts.Children.Add(l); opts.Children.Add(c);
        }
        _address.HorizontalAlignment = HorizontalAlignment.Left;
        _folders.HorizontalAlignment = HorizontalAlignment.Left;
        Opt(0, "Address to use", _address);
        Opt(1, "Put them in", _folders);
        var note = new TextBlock
        {
            Text = "Protocol is guessed from the host's templates (Windows gets RDP, Linux and network gear get SSH). Every imported entry keeps its Zabbix link, so its health shows right away.",
            FontSize = 11, Foreground = Ui.B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
        };
        Grid.SetRow(note, 2); Grid.SetColumn(note, 1);
        opts.Children.Add(note);
        var optBorder = new Border { Background = Ui.B("Panel2"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 10), Child = opts };
        DockPanel.SetDock(optBorder, Dock.Bottom);

        var all = new Button { Content = "Select all", Margin = new Thickness(16, 0, 0, 0) };
        var none = new Button { Content = "Select none", Margin = new Thickness(6, 0, 0, 0) };
        var filters = new WrapPanel { Margin = new Thickness(12, 10, 12, 8) };
        var gl = Ui.Muted("Host group"); gl.Margin = new Thickness(0, 0, 8, 0);
        filters.Children.Add(gl);
        filters.Children.Add(_group);
        filters.Children.Add(_hideExisting);
        filters.Children.Add(all);
        filters.Children.Add(none);
        DockPanel.SetDock(filters, Dock.Top);
        var head = Ui.Cols("26,*,130,90,150", (1, Ui.Head("ZABBIX HOST")), (2, Ui.Head("ADDRESS")), (3, Ui.Head("CREATE AS")), (4, Ui.Head("FOLDER")));
        head.Margin = new Thickness(20, 0, 20, 4);
        DockPanel.SetDock(head, Dock.Top);
        AutomationProperties.SetName(_list, "Zabbix hosts to import");
        _list.ItemTemplate = new FuncDataTemplate<Row>((r, _) => r is null ? null : RowView(r), false);

        Content = new DockPanel { Background = Ui.B("Panel"), Children = { header, footer, optBorder, filters, head, _list } };

        _group.ItemsSource = new[] { AllGroups }.Concat(snapshot.Hosts.SelectMany(h => h.Groups).Distinct().OrderBy(g => g, StringComparer.OrdinalIgnoreCase)).ToList();
        _group.SelectedIndex = 0;
        _group.SelectionChanged += (_, _) => Rebuild();
        _address.SelectionChanged += (_, _) => Rebuild();
        _folders.SelectionChanged += (_, _) => Rebuild();
        _hideExisting.IsCheckedChanged += (_, _) => Rebuild();
        all.Click += (_, _) => { foreach (var r in _rows.Where(r => r.CanSelect)) { r.Selected = true; if (r.Box is { } b) b.IsChecked = true; } UpdateSummary(); };
        none.Click += (_, _) => { foreach (var r in _rows) { r.Selected = false; if (r.Box is { } b) b.IsChecked = false; } UpdateSummary(); };
        _import.Click += (_, _) =>
        {
            var chosen = _rows.Where(r => r.Selected || r.Candidate.Existing is not null).Select(r => r.Candidate with { Kind = r.Kind });
            Plan = ZabbixImport.Plan(chosen, _store.Entries, _parent, _store.User);
            Tag = true;
            Close(true);
        };
        cancel.Click += (_, _) => Close(false);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
        _ready = true;
        Rebuild();
    }

    private static string TryHost(string url)
    {
        try { return ZabbixClient.ApiEndpoint(url).Host; } catch { return url; }
    }

    private Control RowView(Row r)
    {
        var box = new CheckBox { IsChecked = r.Selected, IsEnabled = r.CanSelect, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        AutomationProperties.SetName(box, r.Candidate.Host.DisplayName);
        box.IsCheckedChanged += (_, _) => { r.Selected = box.IsChecked == true; UpdateSummary(); };
        r.Box = box;
        var hint = new TextBlock { Text = r.Hint, FontSize = 10, Foreground = Ui.B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(hint, r.Hint);
        var names = new StackPanel { Margin = new Thickness(0, 0, 8, 0), Children = { new TextBlock { Text = r.Candidate.Host.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis }, hint } };
        var kind = new ComboBox { Width = 76, ItemsSource = Kinds, SelectedItem = r.Kind, IsEnabled = r.CanSelect, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(kind, "Create as");
        kind.SelectionChanged += (_, _) => { if (kind.SelectedItem is EntryKind k) r.Kind = k; };
        var folder = Ui.Muted(r.Candidate.FolderPath);
        ToolTip.SetTip(folder, r.Candidate.FolderPath);
        var g = Ui.Cols("26,*,130,90,150", (0, box), (1, names),
            (2, new TextBlock { Text = r.Candidate.Address, FontFamily = Ui.Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }),
            (3, kind), (4, folder));
        g.Margin = new Thickness(0, 3);
        return g;
    }

    private void Rebuild()
    {
        if (!_ready) return;
        // Keep the person's choices across option changes.
        foreach (var r in _rows)
        {
            if (!r.Selected && r.CanSelect) _deselected.Add(r.Candidate.Host.HostId); else _deselected.Remove(r.Candidate.Host.HostId);
            _kinds[r.Candidate.Host.HostId] = r.Kind;
        }
        var address = _address.SelectedIndex == 1 ? ZabbixAddressChoice.HostName : ZabbixAddressChoice.InterfaceAddress;
        var folders = _folders.SelectedIndex == 1 ? ZabbixFolderChoice.SingleFolder : ZabbixFolderChoice.PerHostGroup;
        var group = _group.SelectedItem as string ?? AllGroups;
        _rows = ZabbixImport.Candidates(_snapshot, _store.Entries, address, folders)
            .Where(c => group == AllGroups || c.Host.Groups.Contains(group))
            .Where(c => _hideExisting.IsChecked != true || c.Existing is null)
            .Select(c =>
            {
                var row = new Row(c, !_deselected.Contains(c.Host.HostId));
                if (_kinds.TryGetValue(c.Host.HostId, out var k)) row.Kind = k;
                return row;
            })
            .ToList();
        _list.ItemsSource = _rows;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var n = _rows.Count(r => r.Selected);
        var link = _rows.Count(r => r.Candidate.Existing is { } e && e.ZabbixHostId != r.Candidate.Host.HostId);
        _summary.Text = $"{n} new entr{(n == 1 ? "y" : "ies")}" + (link > 0 ? $", {link} existing one{(link == 1 ? "" : "s")} get linked" : "");
        _import.Content = n > 0 ? $"Import {n}" : link > 0 ? "Link" : "Import";
        _import.IsEnabled = n > 0 || link > 0;
    }
}
