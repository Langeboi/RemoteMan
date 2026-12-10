using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.Core.Integrations.Zabbix;
using RemoteMan.Core.Model;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Editor;

/// <summary>Pick the Zabbix host for an entry. Likely matches come first.</summary>
public sealed class ZabbixLinkWindow : Window
{
    public sealed record ZabbixHostRow(ZabbixHost Host, ZabbixHealthState State, string Name, string Address, string Group, string Suggestion)
    {
        public bool HasSuggestion => Suggestion.Length > 0;
        public string SearchText => $"{Name} {Host.Host} {Address} {Group}";
    }

    private readonly List<ZabbixHostRow> _all;
    private readonly ListBox _hosts = new();
    private readonly TextBox _search = new() { PlaceholderText = "Search Zabbix hosts by name, IP or group", Height = 28 };
    private readonly TextBlock _current = new() { FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _unlink = new() { Content = "Unlink", MinWidth = 70, VerticalAlignment = VerticalAlignment.Center };
    private string? _chosen;

    /// <summary>The picked hostid, or null to unlink.</summary>
    public string? ChosenHostId => _chosen;

    public ZabbixLinkWindow(ZabbixSnapshot snapshot, Entry entry)
    {
        Title = "Link to Zabbix host";
        Width = 620; Height = 560; MinWidth = 460; MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _chosen = entry.ZabbixHostId;

        var suggestions = snapshot.Matcher.Suggestions(entry).ToDictionary(s => s.Host.HostId, s => s.Why);
        _all = snapshot.Hosts
            .Select(h => new ZabbixHostRow(h, snapshot.HealthOf(h).State, h.DisplayName + (h.Enabled ? "" : " (disabled)"), h.MainInterface?.Address ?? "",
                string.Join(", ", h.Groups), suggestions.TryGetValue(h.HostId, out var why) ? $"Likely match: {why}" : ""))
            .OrderBy(r => r.HasSuggestion ? 0 : 1).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var muted = AvaloniaThemes.GetBrush("Muted");
        var heading = new TextBlock { Text = $"Link to Zabbix host: {entry.Name}", FontWeight = FontWeight.SemiBold, Margin = new Thickness(12, 10, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis };

        var currentBox = new DockPanel();
        DockPanel.SetDock(_unlink, Dock.Right);
        currentBox.Children.Add(_unlink);
        var cs = new StackPanel();
        cs.Children.Add(new TextBlock { Text = "Linked Zabbix host", FontSize = 11, Foreground = muted });
        cs.Children.Add(_current);
        currentBox.Children.Add(cs);
        var currentBorder = new Border
        {
            Margin = new Thickness(12, 10, 12, 0), Padding = new Thickness(10, 8), Child = currentBox, CornerRadius = new CornerRadius(4),
            Background = AvaloniaThemes.GetBrush("Inset"), BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(1),
        };
        _search.Margin = new Thickness(12, 10, 12, 8);
        AutomationProperties.SetName(_search, "Search Zabbix hosts");
        AutomationProperties.SetName(_hosts, "Zabbix hosts");
        _hosts.Margin = new Thickness(12, 0, 12, 12);
        _hosts.ItemTemplate = new FuncDataTemplate<ZabbixHostRow>((r, _) => r is null ? null : Row(r), false);
        _hosts.ItemsSource = _all;

        var ok = new Button { Content = "OK", MinWidth = 76, IsDefault = true };
        ok.Classes.Add("accent");
        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var footer = new DockPanel { Margin = new Thickness(10, 8) };
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(new TextBlock
        {
            Text = "The link is saved on the entry, so everyone on this data source sees the same health.",
            FontSize = 11, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var footerBorder = new Border { Child = footer, BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(0, 1, 0, 0) };

        var root = new DockPanel();
        DockPanel.SetDock(footerBorder, Dock.Bottom);
        root.Children.Add(footerBorder);
        foreach (var top in new Control[] { heading, currentBorder, _search }) { DockPanel.SetDock(top, Dock.Top); root.Children.Add(top); }
        root.Children.Add(_hosts);
        Content = root;

        _hosts.SelectionChanged += (_, _) => { if (_hosts.SelectedItem is ZabbixHostRow r) { _chosen = r.Host.HostId; ShowCurrent(); } };
        _hosts.DoubleTapped += (_, _) => { if (_hosts.SelectedItem is ZabbixHostRow) Close(true); };
        _search.TextChanged += (_, _) =>
        {
            var q = (_search.Text ?? "").Trim();
            _hosts.ItemsSource = q.Length == 0 ? _all : _all.Where(r => r.SearchText.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        };
        _unlink.Click += (_, _) => { _chosen = null; _hosts.SelectedItem = null; ShowCurrent(); };
        ok.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };

        var current = _all.FirstOrDefault(r => r.Host.HostId == _chosen);
        if (current is not null) { _hosts.SelectedItem = current; _hosts.ScrollIntoView(current); }
        ShowCurrent();
        Opened += (_, _) => _search.Focus();
    }

    private static Control Row(ZabbixHostRow r)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*,130,130"), Margin = new Thickness(0, 3) };
        var color = r.State switch
        {
            ZabbixHealthState.High or ZabbixHealthState.Unreachable => AvaloniaThemes.GetBrush("Bad"),
            ZabbixHealthState.Warning => AvaloniaThemes.GetBrush("Warn"),
            _ => null,
        };
        if (color is not null) g.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = color, HorizontalAlignment = HorizontalAlignment.Left });
        var names = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        names.Children.Add(new TextBlock { Text = r.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        if (r.HasSuggestion) names.Children.Add(new TextBlock { Text = r.Suggestion, FontSize = 10, Foreground = AvaloniaThemes.GetBrush("Link") });
        Grid.SetColumn(names, 1);
        g.Children.Add(names);
        var addr = new TextBlock { Text = r.Address, FontFamily = new FontFamily("monospace"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(addr, 2);
        g.Children.Add(addr);
        var grp = new TextBlock { Text = r.Group, Foreground = AvaloniaThemes.GetBrush("Muted"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(grp, 3);
        g.Children.Add(grp);
        return g;
    }

    private void ShowCurrent()
    {
        var r = _all.FirstOrDefault(x => x.Host.HostId == _chosen);
        _current.Text = r is null ? "Not linked. Pick a host below." : $"{r.Host.DisplayName}  (hostid {r.Host.HostId})";
        _current.Foreground = AvaloniaThemes.GetBrush(r is null ? "Faint" : "Text");
        _unlink.IsEnabled = r is not null;
    }
}
