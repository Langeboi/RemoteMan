using Avalonia.Styling;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Integrations.Oxidized;
using RemoteMan.Desktop.Platform;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>A saved config in the version list.</summary>
public sealed class BackupVersionRow(OxidizedVersion? version, DateTimeOffset date, bool isLatest) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Null for "the latest config" when Oxidized keeps no history.</summary>
    public OxidizedVersion? Version { get; } = version;
    public DateTimeOffset Date { get; } = date;
    public bool IsLatest { get; } = isLatest;
    public string Key => Version?.Oid ?? "latest";

    public string DateText => Date.ToLocalTime().ToString("d MMM HH:mm");
    public string AgeText => OxidizedSnapshot.Age(Date, DateTimeOffset.UtcNow);
    public string CompareName => (IsLatest ? "latest, " : "") + Date.ToLocalTime().ToString("d MMM yyyy HH:mm");
    public override string ToString() => CompareName;
    public string Tip => Version is { } v
        ? $"{Date.ToLocalTime():dddd d MMMM yyyy HH:mm:ss}\nVersion {v.Number}, {v.Oid[..Math.Min(10, v.Oid.Length)]}" + (v.Message is { Length: > 0 } m ? $"\n{m}" : "")
        : $"{Date.ToLocalTime():dddd d MMMM yyyy HH:mm}";

    private string _added = "", _removed = "", _note = "";
    private bool _isCompare;
    public string AddedText { get => _added; set => Set(ref _added, value); }
    public string RemovedText { get => _removed; set => Set(ref _removed, value); }
    /// <summary>"first" on the oldest version.</summary>
    public string NoteText { get => _note; set => Set(ref _note, value); }
    /// <summary>The version the selected one is being compared against (orange bar).</summary>
    public bool IsCompare { get => _isCompare; set => Set(ref _isCompare, value); }
}

/// <summary>One line in the config view. Kind: "" (unchanged), add, del or gap.</summary>
public sealed class ConfigLineRow(string no, string mark, string text, string kind) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string No { get; } = no;
    public string Mark { get; } = mark;
    public string Text { get; } = text;
    public string Kind { get; } = kind;
    public bool IsComment => Kind != "gap" && (Text.StartsWith('!') || Text.StartsWith('#'));
    private bool _hit;
    public bool Hit
    {
        get => _hit;
        set { if (_hit == value) return; _hit = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Hit))); }
    }
}

/// <summary>Config backups tab: a device's configs from Oxidized, every version, and what changed between them.</summary>
public sealed class ConfigBackupsView : Border
{
    private const int CountedVersions = 40;
    private const int Context = 3;
    private static IBrush B(string key) => AvaloniaThemes.GetBrush(key);
    private static FontFamily Mono => (FontFamily?)Application.Current?.FindResource("MonoFont") ?? FontFamily.Default;

    private readonly ConfigBackupsSessionViewModel _vm;
    private OxidizedClient? _client;
    private CancellationTokenSource? _cts;
    private readonly Dictionary<string, string[]> _texts = new();
    private List<BackupVersionRow> _rows = new();
    private List<ConfigLineRow> _lines = new();
    private bool _started, _quietCompare;
    private int _render;

    private readonly TextBlock _nodeName = new() { FontWeight = FontWeight.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _model = Chip(), _group = Chip(), _ip = Chip();
    private readonly Ellipse _statusDot = new() { Width = 7, Height = 7, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _backUp = new() { Content = "Back up now", Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _versionsTitle = PaneTitle("VERSIONS");
    private readonly TextBlock _versionsNote = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 8), IsVisible = false };
    private readonly ListBox _versions = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly ToggleButton _configMode = new() { Content = "Config", Padding = new Thickness(10, 0), MinWidth = 64, IsChecked = true, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly ToggleButton _changesMode = new() { Content = "Changes", Padding = new Thickness(10, 0), MinWidth = 64, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _comparePanel = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), IsVisible = false };
    private readonly ComboBox _compare = new() { MinWidth = 170 };
    private readonly TextBlock _summary = new() { FontSize = 11, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBox _find = new() { Width = 150, PlaceholderText = "Find", Padding = new Thickness(6, 2) };
    private readonly ListBox _linesList = new() { BorderThickness = new Thickness(0), Padding = new Thickness(0, 4), SelectionMode = SelectionMode.Multiple, FontSize = 12 };
    private readonly TextBlock _overlay = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Text = "Loading from Oxidized…" };

    public ConfigBackupsView(ConfigBackupsSessionViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        Background = B("Work");
        foreach (var t in new[] { _versionsNote, _summary, _overlay }) t.Foreground = B("Muted");
        _nodeName.Foreground = B("TextStrong");
        _ip.FontFamily = Mono;
        _linesList.FontFamily = Mono;
        _linesList.Background = B("Work");
        Child = BuildLayout();
        _linesList.Styles.Add(ItemStyle(new Thickness(0)));
        _versions.Styles.Add(ItemStyle(new Thickness(0, 5, 10, 5)));
        AttachedToVisualTree += async (_, _) =>
        {
            if (_started) return;
            _started = true;
            vm.Disposed += (_, _) => { _cts?.Cancel(); _client?.Dispose(); _client = null; };
            await LoadAsync();
        };
    }

    private static Avalonia.Styling.Style ItemStyle(Thickness padding) => new(x => x.OfType<ListBoxItem>())
    {
        Setters = { new Avalonia.Styling.Setter(PaddingProperty, padding), new Avalonia.Styling.Setter(MinHeightProperty, 0.0) },
    };

    private static Control Left(Control c) { DockPanel.SetDock(c, Dock.Left); return c; }

    private static TextBlock Chip() => new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), Foreground = B("Muted") };
    private static TextBlock PaneTitle(string text) => new() { Text = text, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = B("Muted"), VerticalAlignment = VerticalAlignment.Center };

    private Control BuildLayout()
    {
        // Device header
        var refresh = new Button { Content = "⟳", Width = 26, Padding = new Thickness(0), Classes = { "flat" }, HorizontalContentAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(refresh, "Refresh from Oxidized");
        AutomationProperties.SetName(refresh, "Refresh");
        ToolTip.SetTip(_backUp, "Ask Oxidized to back up this device next");
        var openIn = new Button { Content = "Open in Oxidized", Margin = new Thickness(6, 0, 0, 0) };
        refresh.Click += async (_, _) => { await LoadAsync(); _ = _vm.RefreshNodes(); };
        _backUp.Click += async (_, _) => await BackUpNowAsync();
        openIn.Click += (_, _) => OpenInOxidized();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { refresh, _backUp, openIn } };
        DockPanel.SetDock(actions, Dock.Right);
        var info = new WrapPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _nodeName, _model, _group, _ip, new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _statusDot, _statusText } } },
        };
        var header = new Border
        {
            Background = B("Panel"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 6),
            Child = new DockPanel { Children = { actions, info } },
        };
        DockPanel.SetDock(header, Dock.Top);

        // Versions
        var lines = PaneTitle("LINES");
        DockPanel.SetDock(lines, Dock.Right);
        var vTop = new Border
        {
            Height = 30, BorderBrush = B("BorderSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 0),
            Child = new DockPanel { Children = { lines, _versionsTitle } },
        };
        DockPanel.SetDock(vTop, Dock.Top);
        DockPanel.SetDock(_versionsNote, Dock.Bottom);
        AutomationProperties.SetName(_versions, "Config versions");
        ScrollViewer.SetHorizontalScrollBarVisibility(_versions, ScrollBarVisibility.Disabled);
        _versions.ItemTemplate = new FuncDataTemplate<BackupVersionRow>((r, _) => r is null ? null : VersionRow(r), false);
        _versions.SelectionChanged += (_, _) => OnVersionChanged();
        var versionsPane = new DockPanel { Background = B("Panel"), Children = { vTop, _versionsNote, _versions } };

        // Config or changes
        var findHelp = "Find (Enter for the next one)";
        ToolTip.SetTip(_find, findHelp);
        AutomationProperties.SetName(_find, "Find in config");
        _find.TextChanged += (_, _) => { ApplyFind(); NextHit(-1); };
        _find.KeyDown += (_, e) => { if (e.Key == Key.Enter) { NextHit(_linesList.SelectedIndex); e.Handled = true; } };
        var copy = new Button { Content = "Copy", Margin = new Thickness(6, 0, 0, 0) };
        ToolTip.SetTip(copy, "Copy this version's whole config");
        copy.Click += async (_, _) =>
        {
            if (Current is { } cur && _texts.TryGetValue(cur.Key, out var text)) await SetClipboardAsync(string.Join("\n", text), $"Copied the config from {cur.CompareName}");
        };
        var saveAs = new Button { Content = "Save as…", Margin = new Thickness(6, 0, 0, 0) };
        saveAs.Click += async (_, _) => await SaveAsAsync();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { _find, copy, saveAs } };
        DockPanel.SetDock(tools, Dock.Right);
        _configMode.Click += (_, _) => SetMode(false);
        _changesMode.Click += (_, _) => SetMode(true);
        var modes = new Border
        {
            BorderBrush = B("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _configMode, _changesMode } },
        };
        AutomationProperties.SetName(_compare, "Compare against");
        _compare.SelectionChanged += (_, _) => { if (!_quietCompare) _ = RenderAsync(); };
        _comparePanel.Children.Add(new TextBlock { Text = "against", Foreground = B("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _comparePanel.Children.Add(_compare);
        var bar = new Border
        {
            Background = B("Panel2"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 4),
            Child = new DockPanel { Children = { tools, Left(new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { modes, _comparePanel } }), _summary } },
        };
        DockPanel.SetDock(bar, Dock.Top);
        AutomationProperties.SetName(_linesList, "Config text");
        ScrollViewer.SetHorizontalScrollBarVisibility(_linesList, ScrollBarVisibility.Auto);
        _linesList.ItemTemplate = new FuncDataTemplate<ConfigLineRow>((l, _) => l is null ? null : LineRow(l), false);
        _linesList.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { e.Handled = true; await CopyLinesAsync(); }
        };
        var copyLines = new MenuItem { Header = "Copy" };
        copyLines.Click += async (_, _) => await CopyLinesAsync();
        _linesList.ContextMenu = new ContextMenu { Items = { copyLines } };
        var configPane = new DockPanel { Children = { bar, new Grid { Children = { _linesList, _overlay } } } };

        var split = new GridSplitter { Width = 1, Background = B("Border"), ResizeDirection = GridResizeDirection.Columns };
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("230,1,*") };
        body.ColumnDefinitions[0].MinWidth = 160;
        body.ColumnDefinitions[0].MaxWidth = 420;
        Grid.SetColumn(split, 1);
        Grid.SetColumn(configPane, 2);
        body.Children.Add(versionsPane);
        body.Children.Add(split);
        body.Children.Add(configPane);
        return new DockPanel { Children = { header, body } };
    }

    private static Control VersionRow(BackupVersionRow r)
    {
        var counts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 34 };
        TextBlock Count(string path, string brush) => Bound(new TextBlock { Foreground = B(brush), FontSize = 10.5, TextAlignment = TextAlignment.Right }, r, path);
        var added = Count(nameof(BackupVersionRow.AddedText), "Ok");
        added.FontFamily = Mono;
        var removed = Count(nameof(BackupVersionRow.RemovedText), "Bad");
        removed.FontFamily = Mono;
        counts.Children.Add(added);
        counts.Children.Add(removed);
        counts.Children.Add(Count(nameof(BackupVersionRow.NoteText), "Faint"));
        DockPanel.SetDock(counts, Dock.Right);
        var date = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = r.DateText } } };
        if (r.IsLatest)
            date.Children.Add(new Border
            {
                Background = B("Accent"), CornerRadius = new CornerRadius(2), Padding = new Thickness(4, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "latest", FontSize = 9.5, Foreground = B("OnAccent") },
            });
        var age = new TextBlock { Text = r.AgeText, FontSize = 11, Foreground = B("Muted") };
        ToolTip.SetTip(age, r.Tip);
        var stripe = new Border { Width = 2, Margin = new Thickness(0, 0, 8, 0) };
        stripe.Bind(Border.BackgroundProperty, new ReflectionBinding(nameof(BackupVersionRow.IsCompare))
        {
            Source = r, Converter = new FuncValueConverter<bool, IBrush>(c => c ? B("Warn") : Brushes.Transparent),
        });
        DockPanel.SetDock(stripe, Dock.Left);
        return new DockPanel { Children = { stripe, counts, new StackPanel { Children = { date, age } } } };
    }

    private static TextBlock Bound(TextBlock t, object source, string path)
    {
        t.Bind(TextBlock.TextProperty, new ReflectionBinding(path) { Source = source });
        return t;
    }

    private static Control LineRow(ConfigLineRow l)
    {
        var text = new TextBlock { Text = l.Text, Padding = new Thickness(0, 0, 16, 0) };
        IBrush normal = l.Kind == "gap" || l.IsComment ? B("Faint") : B("Text");
        text.Bind(TextBlock.BackgroundProperty, new ReflectionBinding(nameof(ConfigLineRow.Hit)) { Source = l, Converter = new FuncValueConverter<bool, IBrush>(h => h ? new SolidColorBrush(Color.Parse("#5A4A1A")) : Brushes.Transparent) });
        text.Bind(TextBlock.ForegroundProperty, new ReflectionBinding(nameof(ConfigLineRow.Hit)) { Source = l, Converter = new FuncValueConverter<bool, IBrush>(h => h ? B("TextStrong") : normal) });
        var mark = new TextBlock { Text = l.Mark, Width = 14, Foreground = l.Kind switch { "add" => B("Ok"), "del" => B("Bad"), _ => B("Faint") } };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { new TextBlock { Text = l.No, Width = 46, TextAlignment = TextAlignment.Right, Padding = new Thickness(0, 0, 12, 0), Foreground = B("Faint") }, mark, text },
        };
        return new Border
        {
            Padding = new Thickness(0, 1),
            Background = l.Kind switch
            {
                "add" => new SolidColorBrush(Color.Parse("#3328A060")),
                "del" => new SolidColorBrush(Color.Parse("#33D04848")),
                "gap" => B("Panel"),
                _ => Brushes.Transparent,
            },
            Child = row,
        };
    }

    // ---------------- loading ----------------

    private async Task LoadAsync()
    {
        var vm = _vm;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var ct = cts.Token;
        ShowNode(vm.Node);
        _overlay.Text = "Loading from Oxidized…";
        _overlay.IsVisible = true;
        vm.StatusText = $"Config backups of {vm.Node.Name}: loading…";
        try
        {
            _client ??= await vm.Connect(ct);
            var nodes = await _client.GetNodesAsync(ct);
            if (nodes.FirstOrDefault(n => n.FullName.Equals(vm.Node.FullName, StringComparison.OrdinalIgnoreCase)) is { } fresh) vm.Node = fresh;
            else throw new OxidizedApiException($"Oxidized no longer has a device called {vm.Node.FullName}.");
            ShowNode(vm.Node);

            var versions = await _client.GetVersionsAsync(vm.Node, ct);
            _texts.Clear();
            if (versions.Count == 0)
            {
                // File output: only the current config, no history.
                _texts["latest"] = LineDiff.Split(await _client.GetLatestAsync(vm.Node, ct));
                _rows = [new BackupVersionRow(null, vm.Node.LastChanged ?? vm.Node.LastRun ?? DateTimeOffset.UtcNow, true)];
                _versionsNote.Text = "Only the latest config. Oxidized keeps every version when its git output is on.";
                _versionsNote.IsVisible = true;
            }
            else
            {
                _rows = versions.Select((v, i) => new BackupVersionRow(v, v.Date, i == 0)).ToList();
                _rows[^1].NoteText = "first";
                _versionsNote.IsVisible = false;
            }
            _versionsTitle.Text = _rows.Count == 1 ? "1 VERSION" : $"{_rows.Count} VERSIONS";
            _versions.ItemsSource = _rows;
            _versions.SelectedIndex = 0;
            vm.StatusText = $"Config backups of {vm.Node.Name}: {_rows.Count} version{(_rows.Count == 1 ? "" : "s")}";
            _ = CountChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _client?.Dispose();
            _client = null;
            _overlay.Text = $"Couldn't load the configs.\n{ex.Message}";
            _overlay.IsVisible = true;
            vm.StatusText = $"Config backups of {vm.Node.Name}: {ex.Message}";
        }
    }

    private void ShowNode(OxidizedNode n)
    {
        _nodeName.Text = n.Name;
        _model.Text = string.IsNullOrEmpty(n.Model) ? "" : $"Model {n.Model}";
        _group.Text = string.IsNullOrEmpty(n.Group) ? "" : $"Group {n.Group}";
        _ip.Text = n.Ip ?? "";
        var when = n.LastRun is { } t ? $"{(t.ToLocalTime().Date == DateTime.Today ? "today" : t.ToLocalTime().ToString("d MMM"))} {t.ToLocalTime():HH:mm}" : "";
        _statusText.Text = n.NeverRan ? "Not backed up yet" : $"Last run {when}, {n.StatusText}";
        _statusDot.Fill = B(n.IsOk ? "Ok" : n.IsFailing ? "Warn" : "Faint");
    }

    private async Task<string[]> TextAsync(BackupVersionRow row, CancellationToken ct)
    {
        if (_texts.TryGetValue(row.Key, out var t)) return t;
        if (_client is null || row.Version is null) return [];
        t = LineDiff.Split(await _client.GetVersionTextAsync(_vm.Node, row.Version, ct));
        _texts[row.Key] = t;
        return t;
    }

    /// <summary>Fills in lines added and removed for the newest versions, one at a time.</summary>
    private async Task CountChangesAsync(CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < Math.Min(_rows.Count - 1, CountedVersions); i++)
            {
                var newer = await TextAsync(_rows[i], ct);
                var older = await TextAsync(_rows[i + 1], ct);
                var (a, r) = LineDiff.Count(LineDiff.Compare(older, newer));
                _rows[i].AddedText = $"+{a}";
                _rows[i].RemovedText = $"−{r}";
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* counts are a nicety; the selected version still loads */ }
        catch (OperationCanceledException) { }
    }

    // ---------------- showing ----------------

    private BackupVersionRow? Current => _versions.SelectedItem as BackupVersionRow;
    private BackupVersionRow? CompareTo => _compare.SelectedItem as BackupVersionRow;
    private bool ShowingChanges => _changesMode.IsChecked == true;

    private void OnVersionChanged()
    {
        if (Current is not { } cur) return;
        _quietCompare = true;
        var idx = _rows.IndexOf(cur);
        var older = _rows.Skip(idx + 1).ToList();
        _compare.ItemsSource = older;
        _compare.SelectedIndex = older.Count > 0 ? 0 : -1;
        _quietCompare = false;
        _ = RenderAsync();
    }

    private void SetMode(bool changes)
    {
        _configMode.IsChecked = !changes;
        _changesMode.IsChecked = changes;
        _ = RenderAsync();
    }

    private async Task RenderAsync()
    {
        if (Current is not { } cur || _cts is null) return;
        var ticket = ++_render;
        var ct = _cts.Token;
        foreach (var r in _rows) r.IsCompare = ShowingChanges && r == CompareTo;
        _comparePanel.IsVisible = ShowingChanges && _rows.Count > 1;
        try
        {
            if (!_texts.ContainsKey(cur.Key)) { _overlay.Text = "Loading from Oxidized…"; _overlay.IsVisible = true; }
            var text = await TextAsync(cur, ct);
            if (ticket != _render) return;

            var rows = new List<ConfigLineRow>();
            if (!ShowingChanges)
            {
                for (var i = 0; i < text.Length; i++) rows.Add(new ConfigLineRow((i + 1).ToString(), "", text[i], ""));
                _summary.Text = $"{text.Length} lines · {cur.CompareName}";
                _overlay.IsVisible = false;
            }
            else if (CompareTo is not { } other)
            {
                _summary.Text = "";
                _overlay.Text = _rows.Count == 1
                    ? "There's only one version, so nothing to compare yet."
                    : "This is the first version Oxidized has. Pick a newer one to see what changed.";
                _overlay.IsVisible = true;
            }
            else
            {
                var old = await TextAsync(other, ct);
                if (ticket != _render) return;
                var diff = LineDiff.Compare(old, text);
                var (a, r) = LineDiff.Count(diff);
                // Changed lines with a few lines of context around them, like git.
                var keep = new bool[diff.Count];
                for (var i = 0; i < diff.Count; i++)
                    if (diff[i].Kind != DiffKind.Same)
                        for (var k = Math.Max(0, i - Context); k <= Math.Min(diff.Count - 1, i + Context); k++) keep[k] = true;
                var skipped = 0;
                for (var i = 0; i < diff.Count; i++)
                {
                    if (!keep[i]) { skipped++; continue; }
                    if (skipped > 0) { rows.Add(new ConfigLineRow("", "", $"⋯ {skipped} unchanged line{(skipped == 1 ? "" : "s")}", "gap")); skipped = 0; }
                    var d = diff[i];
                    rows.Add(d.Kind switch
                    {
                        DiffKind.Added => new ConfigLineRow(d.NewLine.ToString(), "+", d.Text, "add"),
                        DiffKind.Removed => new ConfigLineRow(d.OldLine.ToString(), "−", d.Text, "del"),
                        _ => new ConfigLineRow(d.NewLine.ToString(), "", d.Text, ""),
                    });
                }
                if (skipped > 0 && rows.Count > 0) rows.Add(new ConfigLineRow("", "", $"⋯ {skipped} unchanged line{(skipped == 1 ? "" : "s")}", "gap"));
                _summary.Text = $"+{a} −{r} against {other.CompareName}";
                if (a + r == 0) { _overlay.Text = $"No changes against {other.CompareName}."; _overlay.IsVisible = true; }
                else _overlay.IsVisible = false;
            }
            _lines = rows;
            _linesList.ItemsSource = rows;
            ApplyFind();
            if (rows.Count > 0) _linesList.ScrollIntoView(0);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ticket != _render) return;
            _overlay.Text = $"Couldn't load this version.\n{ex.Message}";
            _overlay.IsVisible = true;
        }
    }

    // ---------------- find, copy, save ----------------

    private void ApplyFind()
    {
        var q = (_find.Text ?? "").Trim();
        foreach (var l in _lines) l.Hit = q.Length > 0 && l.Kind != "gap" && l.Text.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void NextHit(int after)
    {
        if (_lines.Count == 0 || (_find.Text ?? "").Trim().Length == 0) return;
        for (var n = 1; n <= _lines.Count; n++)
        {
            var i = (after + n + _lines.Count) % _lines.Count;
            if (!_lines[i].Hit) continue;
            _linesList.SelectedIndex = i;
            _linesList.ScrollIntoView(i);
            return;
        }
    }

    private async Task CopyLinesAsync()
    {
        var picked = (_linesList.SelectedItems?.Cast<ConfigLineRow>() ?? []).Where(l => l.Kind != "gap").OrderBy(l => _lines.IndexOf(l)).Select(l => l.Text).ToList();
        if (picked.Count > 0) await SetClipboardAsync(string.Join("\n", picked), $"Copied {picked.Count} line{(picked.Count == 1 ? "" : "s")}");
    }

    private async Task SetClipboardAsync(string text, string done)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, text);
            _vm.StatusText = done;
            _summary.Text = done;
        }
        catch (Exception ex) { _summary.Text = $"Couldn't copy: {ex.Message}"; }
    }

    private async Task SaveAsAsync()
    {
        if (Current is not { } cur || !_texts.TryGetValue(cur.Key, out var text)) return;
        var safe = string.Concat(_vm.Node.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var path = await RemoteMan.App.Platform.Ui.Platform.PickSaveFileAsync("Save config", $"{safe}_{cur.Date.ToLocalTime():yyyy-MM-dd_HHmm}.txt", "Text file", ".txt");
        if (path is null) return;
        try
        {
            await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, text) + Environment.NewLine);
            _summary.Text = $"Saved {Path.GetFileName(path)}";
        }
        catch (Exception ex) { _summary.Text = $"Couldn't save: {ex.Message}"; }
    }

    // ---------------- Oxidized actions ----------------

    private async Task BackUpNowAsync()
    {
        var vm = _vm;
        _backUp.IsEnabled = false;
        try
        {
            _client ??= await vm.Connect(_cts?.Token ?? default);
            await _client.BackUpNowAsync(vm.Node);
            _statusText.Text = "Oxidized will back this device up next. This tab refreshes in a minute.";
            _statusDot.Fill = B("Faint");
            await Task.Delay(TimeSpan.FromSeconds(60));
            if (_client is not null)
            {
                await LoadAsync();
                _ = vm.RefreshNodes();
            }
        }
        catch (Exception ex) { _statusText.Text = $"Back up now failed: {ex.Message}"; }
        finally { _backUp.IsEnabled = true; }
    }

    private void OpenInOxidized()
    {
        var url = OxidizedClient.NodePageUrl(_vm.OxidizedUrl, _vm.Node);
        if (_vm.OpenPage is { } open) { open(url); return; }
        try { Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false }); }
        catch (Exception ex) { _summary.Text = ex.Message; }
    }
}
