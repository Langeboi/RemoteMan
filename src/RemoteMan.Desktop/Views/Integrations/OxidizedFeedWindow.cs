using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using RemoteMan.App.Services;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Integrations.Oxidized;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace RemoteMan.Desktop.Views.Integrations;

/// <summary>
/// Every SSH entry as Oxidized gets it from the RemoteMan server, with a tick per entry for whether it goes to Oxidized,
/// and the devices that are only in Oxidized (tick to keep them in its list).
/// </summary>
public sealed class OxidizedFeedWindow : Window
{
    private const string Cols = "28,16,*,150,150,70,190";

    /// <summary>One line in the list: an SSH entry, or a device that's only in Oxidized. Builds and updates its own row.</summary>
    private sealed class Row
    {
        private readonly OxidizedFeedWindow _w;
        private bool _isChecked;
        private Control? _view;
        private CheckBox? _box;
        private Ellipse? _dot;
        private TextBlock? _status;

        public Row(OxidizedFeedWindow w, OxidizedFeedItem? item, OxidizedNode? only, bool isChecked)
        {
            _w = w;
            Item = item;
            Only = only;
            _isChecked = isChecked;
        }

        public OxidizedFeedItem? Item { get; }
        public OxidizedNode? Only { get; init; }
        public OxidizedKeptNode? Kept { get; init; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                if (_box is not null && _box.IsChecked != value) _box.IsChecked = value;
                Refresh();
                _w.OnRowTicked();
            }
        }

        public bool CanCheck => Item is null || Item.State != OxidizedFeedState.LeftOut;
        public bool IsDevice => Item is null;
        public bool InOxidized => Item?.Node is not null || Only is not null;
        public string Name => Item?.Entry.Name ?? Only?.Name ?? Kept?.Name ?? "";
        public string Sub => Item is { } i
            ? (i.State != OxidizedFeedState.LeftOut && !string.Equals(i.FullName, i.Entry.Name, StringComparison.Ordinal) ? $"In Oxidized as {i.FullName}" : "")
            : "Only in Oxidized, no entry in RemoteMan";
        public string Address => Item is { Ip: { } ip } i ? (i.Port == 22 ? ip : $"{ip}:{i.Port}") : Only?.Ip ?? Kept?.Ip ?? "";
        private string Id => Item is null ? "" : OxidizedFeed.IdKey(Item.Entry.Id);
        public bool CanPickModel => Item is { State: not OxidizedFeedState.LeftOut } && _w._canChange;
        private string AutoModel => OxidizedFeed.ModelFor(Item!.Entry, _w.Options.DefaultModel) ?? "Oxidized's default";
        private string AutoLabel => $"auto: {AutoModel}";
        private string ModelTip => _w._models.ContainsKey(Id)
            ? "Picked here. Choose the auto line to let RemoteMan work it out again."
            : $"Worked out by RemoteMan ({AutoModel}). Pick or type another Oxidized model to change it.";

        public string ModelPick
        {
            get => Item is null ? "" : _w._models.TryGetValue(Id, out var m) ? m : AutoLabel;
            set
            {
                if (Item is null) return;
                var v = (value ?? "").Trim().ToLowerInvariant();
                var auto = v.Length == 0 || v.StartsWith("auto", StringComparison.Ordinal);
                var had = _w._models.TryGetValue(Id, out var old) ? old : null;
                if (auto) _w._models.Remove(Id); else _w._models[Id] = v;
                if ((auto ? null : v) != had) _w.OnModelPicked();
                if (_modelBox is not null)
                {
                    var shown = ModelPick;
                    if (_modelBox.Text != shown) _modelBox.Text = shown;
                    ToolTip.SetTip(_modelBox, ModelTip);
                }
            }
        }

        private AutoCompleteBox? _modelBox;

        private string Model => Item is { } it ? it.Model ?? (it.State == OxidizedFeedState.LeftOut ? "" : "default") : Only?.Model ?? Kept?.Model ?? "";
        private string Login => Item is null ? "Oxidized's" : Item.State == OxidizedFeedState.LeftOut ? "" : _w.HasLogin(Item) ? "Entry's" : "Oxidized's";
        private string Tip => Item is { State: OxidizedFeedState.LeftOut } i ? $"{i.Why}: not sent to Oxidized" : Login == "Oxidized's" && Item is not null
            ? "No login on this entry (or sending logins is off): Oxidized uses the username and password in its config." : "";

        private string StatusText => (Item, IsChecked) switch
        {
            ({ State: OxidizedFeedState.LeftOut } i, _) => i.Why,
            (not null, true) when InOxidized => "In Oxidized",
            (not null, true) => _w.HasSnapshot ? "Missing: added on next reload" : "Sent to Oxidized",
            (not null, false) when InOxidized => "Removed on next reload",
            (not null, false) => "Not sent",
            (null, true) => "Kept in Oxidized",
            (null, false) => "Leaves Oxidized on next reload",
        };

        private string StatusKey => StatusText.StartsWith("Missing", StringComparison.Ordinal) ? "Warn"
            : StatusText.StartsWith("Removed", StringComparison.Ordinal) || StatusText.StartsWith("Leaves", StringComparison.Ordinal) ? "Bad"
            : IsChecked ? "Text" : "Muted";

        private string DotKey => !CanCheck || !IsChecked ? "Faint" : InOxidized ? "Ok" : "Warn";

        private void Refresh()
        {
            if (_status is not null) { _status.Text = StatusText; _status.Foreground = Ui.B(StatusKey); }
            if (_dot is not null) _dot.Fill = Ui.B(DotKey);
        }

        public Control View => _view ??= Build();

        private Control Build()
        {
            _box = new CheckBox { IsChecked = IsChecked, IsEnabled = CanCheck, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
            AutomationProperties.SetName(_box, Name);
            _box.IsCheckedChanged += (_, _) => IsChecked = _box.IsChecked == true;
            _dot = new Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            var names = new StackPanel { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(new TextBlock { Text = Name, Foreground = Ui.B("TextStrong"), TextTrimming = TextTrimming.CharacterEllipsis });
            if (Sub.Length > 0) names.Children.Add(new TextBlock { Text = Sub, FontSize = 11, Foreground = Ui.B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis });
            Control model;
            if (CanPickModel)
            {
                _modelBox = new AutoCompleteBox
                {
                    ItemsSource = new[] { AutoLabel }.Concat(OxidizedFeed.CommonModels).ToList(), Text = ModelPick, FilterMode = AutoCompleteFilterMode.None,
                    MinimumPrefixLength = 0, FontSize = 12, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(_modelBox, "Oxidized model");
                ToolTip.SetTip(_modelBox, ModelTip);
                _modelBox.LostFocus += (_, _) => ModelPick = _modelBox.Text ?? "";
                _modelBox.DropDownClosed += (_, _) => { if (_modelBox.SelectedItem is string s) ModelPick = s; };
                _modelBox.GotFocus += (_, _) => _modelBox.IsDropDownOpen = true;
                model = _modelBox;
            }
            else model = Cell(Model);
            _status = Cell(StatusText);
            _status.Margin = new Thickness(0);
            var g = Ui.Cols(Cols, (0, _box), (1, _dot), (2, names), (3, new TextBlock { Text = Address, FontFamily = Ui.Mono, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) }),
                (4, model), (5, Cell(Login)), (6, _status));
            Refresh();
            var border = new Border { Background = Brushes.Transparent, BorderBrush = Ui.B("BorderSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 5), Child = g };
            if (Tip.Length > 0) ToolTip.SetTip(border, Tip);
            border.PointerEntered += (_, _) => border.Background = Ui.B("Hover");
            border.PointerExited += (_, _) => border.Background = Brushes.Transparent;
            return border;
        }

        private static TextBlock Cell(string text) => new() { Text = text, Foreground = Ui.B("Text"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) };
    }

    private enum Show { All, Missing, InOxidized, NotSent, OnlyInOxidized }

    private readonly MainViewModel _vm;
    private readonly bool _canChange;
    private bool _loading = true;
    /// <summary>Set once the window is up: text boxes report their first text late, which isn't a change.</summary>
    private bool _ready;
    private bool _bulk;
    private List<Row> _rows = [];
    private OxidizedFeedSync _sync = new();
    private Dictionary<string, string> _models = new();

    private readonly TextBlock _heading = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _subHeading = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
    private readonly TextBlock _status = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _reload = new() { Content = "Ask Oxidized to reload now" };
    private readonly Button _save = Ui.Accent("Save");
    private readonly ComboBox _groupBox = new() { Margin = new Thickness(0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _modelBox = new() { Margin = new Thickness(0, 2) };
    private readonly TextBox _tagBox = new() { Margin = new Thickness(0, 2) };
    private readonly CheckBox _loginsBox = new() { Content = "Send each entry's login (sealed so only the RemoteMan server can open it)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4), MinWidth = 0 };
    private readonly CheckBox _autoAddBox = new() { Content = "Add new SSH entries to Oxidized automatically", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4), MinWidth = 0 };
    private readonly ComboBox _showBox = new() { Width = 190 };
    private readonly TextBox _search = new() { Width = 220, Height = 26, Margin = new Thickness(8, 0, 0, 0), PlaceholderText = "Find by name or address" };
    private readonly AutoCompleteBox _bulkModel = new() { Width = 120, MinimumPrefixLength = 0, FilterMode = AutoCompleteFilterMode.None };
    private readonly Button _bulkModelButton = new() { Content = "Set model", MinWidth = 70, Margin = new Thickness(6, 0, 14, 0) };
    private readonly Button _tickAll = new() { Content = "Tick all", MinWidth = 70 };
    private readonly Button _tickNone = new() { Content = "Untick all", MinWidth = 70, Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _counts = new() { Margin = new Thickness(12, 0), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly CheckBox _headerTick = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, IsThreeState = true };
    private readonly StackPanel _list = new();
    private readonly TextBlock _empty = new() { Margin = new Thickness(12, 14), FontSize = 11, IsVisible = false };
    private readonly TextBox _config = new() { IsReadOnly = true, FontSize = 11, Height = 150, TextWrapping = TextWrapping.NoWrap, AcceptsReturn = true };

    public OxidizedFeedWindow(MainViewModel vm)
    {
        _vm = vm;
        Title = "Oxidized device list";
        Width = 980; Height = 720; MinWidth = 700; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        foreach (var t in new[] { _subHeading, _status, _counts, _empty }) t.Foreground = Ui.B("Muted");
        _heading.Foreground = Ui.B("TextStrong");
        _modelBox.FontFamily = Ui.Mono;
        _config.FontFamily = Ui.Mono;

        var ints = vm.Integrations;
        var cfg = vm.OxidizedCfg;
        _canChange = ints?.CanChange == true;

        var groups = new List<Choice<OxidizedFeedGroup>> { new(OxidizedFeedGroup.None, "No group"), new(OxidizedFeedGroup.TopFolder, "Top-level folder") };
        _groupBox.ItemsSource = groups;
        _groupBox.SelectedItem = groups.First(g => g.Value == cfg.FeedOptions.Group);
        _modelBox.Text = cfg.FeedDefaultModel ?? "";
        _tagBox.Text = cfg.FeedExcludeTag ?? "";
        _loginsBox.IsChecked = cfg.FeedSendLogins;
        _autoAddBox.IsChecked = cfg.FeedAutoAdd;
        foreach (var c in new Control[] { _groupBox, _modelBox, _tagBox, _loginsBox, _autoAddBox, _tickAll, _tickNone, _headerTick, _bulkModel, _bulkModelButton }) c.IsEnabled = _canChange;
        _bulkModel.ItemsSource = new[] { "auto" }.Concat(OxidizedFeed.CommonModels).ToList();
        _models = new(vm.ReadOxidizedFeedSync().Models, StringComparer.OrdinalIgnoreCase);
        ToolTip.SetTip(_modelBox, "Oxidized model for entries without one: ios, aoscx, procurve, fortios, routeros, dnos, linuxgeneric… Empty: Oxidized's own default.");
        ToolTip.SetTip(_tagBox, "SSH entries with this tag are never sent to Oxidized.");
        ToolTip.SetTip(_loginsBox, "An \"Enable\" secret field is sent as the enable password. Entries without a login use the one in Oxidized's config.");
        ToolTip.SetTip(_autoAddBox, "Off: only the entries ticked below go to Oxidized, and new entries wait until you tick them.");
        ToolTip.SetTip(_bulkModel, "Pick a model, then Set model: it goes on every ticked entry shown. \"auto\" lets RemoteMan work it out again.");
        ToolTip.SetTip(_headerTick, "Tick or untick everything shown");

        var shows = new List<Choice<Show>>
        {
            new(Show.All, "Everything"), new(Show.Missing, "Missing from Oxidized"), new(Show.InOxidized, "Already in Oxidized"),
            new(Show.NotSent, "Not sent"), new(Show.OnlyInOxidized, "Only in Oxidized"),
        };
        _showBox.ItemsSource = shows;
        _showBox.SelectedItem = shows[0];

        var host = ints?.FirstServerHost ?? "<RemoteMan server>";
        _config.Text = $"""
            source:
              default: http
              http:
                url: https://{host}:4433/oxidized/nodes.json
                secure: false          # the RemoteMan server's certificate is self-signed
                read_timeout: 30
                headers:
                  Authorization: "Bearer <token from the admin page>"
                map:
                  name: name
                  ip: ip
                  model: model
                  group: group
                  username: username
                  password: password
                vars_map:
                  ssh_port: ssh_port
                  enable: enable
            """;
        _reload.IsEnabled = vm.OxidizedActive;
        Content = BuildLayout();

        _groupBox.SelectionChanged += (_, _) => OnOptionChanged();
        _modelBox.TextChanged += (_, _) => OnOptionChanged();
        _tagBox.TextChanged += (_, _) => OnOptionChanged();
        _loginsBox.Click += (_, _) => OnOptionChanged();
        _autoAddBox.Click += (_, _) => OnOptionChanged();
        _showBox.SelectionChanged += (_, _) => Filter();
        _search.TextChanged += (_, _) => Filter();
        _tickAll.Click += (_, _) => TickShown(true);
        _tickNone.Click += (_, _) => TickShown(false);
        _headerTick.Click += (_, _) => TickShown(_headerTick.IsChecked == true);
        _bulkModelButton.Click += (_, _) => BulkModel();
        _save.Click += async (_, _) => await SaveAsync();
        _reload.Click += async (_, _) => await ReloadAsync();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        _loading = false;
        Rebuild(keepTicks: false);
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ready = true, Avalonia.Threading.DispatcherPriority.Background);
    }

    private Control BuildLayout()
    {
        var top = new Border
        {
            Background = Ui.B("Header"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 10),
            Child = new StackPanel { Children = { _heading, _subHeading } },
        };
        DockPanel.SetDock(top, Dock.Top);
        _save.IsDefault = false;
        var close = new Button { Content = "Close", MinWidth = 76, IsCancel = true };
        close.Click += (_, _) => Close();
        var footer = Ui.Footer(_status, _reload, _save, close);

        // Options
        var opts = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,160,24,Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        void Put(Control c, int row, int col, int span = 1) { Grid.SetRow(c, row); Grid.SetColumn(c, col); Grid.SetColumnSpan(c, span); opts.Children.Add(c); }
        TextBlock Label(string t) { var l = Ui.Muted(t); l.Margin = new Thickness(0, 4, 10, 4); return l; }
        Put(Label("Group for new devices"), 0, 0); Put(_groupBox, 0, 1);
        Put(Label("Model when unknown"), 0, 3); Put(_modelBox, 0, 4);
        Put(Label("Leave out tag"), 1, 0); Put(_tagBox, 1, 1);
        Put(_loginsBox, 1, 3, 2);
        Put(_autoAddBox, 2, 3, 2);
        var optBorder = new Border
        {
            Margin = new Thickness(14, 12, 14, 0), Padding = new Thickness(12, 8), Background = Ui.B("Panel2"), BorderBrush = Ui.B("BorderSoft"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = opts,
        };
        DockPanel.SetDock(optBorder, Dock.Top);

        // Filter and bulk ticks
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { _bulkModel, _bulkModelButton, _tickAll, _tickNone } };
        DockPanel.SetDock(_showBox, Dock.Left);
        DockPanel.SetDock(_search, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        AutomationProperties.SetName(_search, "Find an entry");
        var filters = new DockPanel { Margin = new Thickness(14, 12, 14, 4), Children = { _showBox, _search, right, new Panel() } };
        DockPanel.SetDock(filters, Dock.Top);
        _counts.Margin = new Thickness(16, 0, 14, 8);
        DockPanel.SetDock(_counts, Dock.Top);

        // How-to
        var copy = new Button { Content = "Copy", MinWidth = 70, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (Clipboard is { } cb) await cb.SetTextAsync(_config.Text ?? "");
                _status.Text = "Copied. Put the token from the admin page in it.";
            }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
        var how = new Expander
        {
            Margin = new Thickness(14, 10, 14, 12), Header = "How to point Oxidized at this list", HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Margin = new Thickness(0, 6, 0, 0),
                Children =
                {
                    new TextBlock
                    {
                        FontSize = 11, Foreground = Ui.B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
                        Text = "Oxidized reads its whole device list from one source. Replace the source: section of Oxidized's config (~/.config/oxidized/config) with this, then restart Oxidized. The token is on the RemoteMan server's admin page under Settings.",
                    },
                    _config, copy,
                },
            },
        };
        DockPanel.SetDock(how, Dock.Bottom);

        // The list
        AutomationProperties.SetName(_headerTick, "Tick everything shown");
        var head = Ui.Cols(Cols + ",8", (0, _headerTick), (2, ColHead("Entry")), (3, ColHead("Address")), (4, ColHead("Model")), (5, ColHead("Login")), (6, ColHead("Status")));
        var headBorder = new Border { Background = Ui.B("Header"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 6), Child = head };
        DockPanel.SetDock(headBorder, Dock.Top);
        DockPanel.SetDock(_empty, Dock.Top);
        AutomationProperties.SetName(_list, "SSH entries for Oxidized");
        var listBorder = new Border
        {
            Margin = new Thickness(14, 0), Background = Ui.B("Work"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Child = new DockPanel { Children = { headBorder, _empty, new ScrollViewer { Content = _list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } } },
        };
        return new DockPanel { Background = Ui.B("Panel"), Children = { top, footer, optBorder, filters, _counts, how, listBorder } };
    }

    private static TextBlock ColHead(string text) => new() { Text = text, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Ui.B("Text"), VerticalAlignment = VerticalAlignment.Center };

    private bool HasSnapshot => _vm.OxidizedSnapshot is not null;
    private bool HasLogin(OxidizedFeedItem i) => _loginsBox.IsChecked == true && _sync.Logins.ContainsKey(OxidizedFeed.IdKey(i.Entry.Id));

    private OxidizedFeedOptions Options => new(
        (_groupBox.SelectedItem as Choice<OxidizedFeedGroup>)?.Value ?? OxidizedFeedGroup.None,
        (_modelBox.Text ?? "").Trim(), (_tagBox.Text ?? "").Trim(), _loginsBox.IsChecked == true);

    private void Rebuild(bool keepTicks)
    {
        var ints = _vm.Integrations;
        var snap = _vm.OxidizedSnapshot;
        var store = _vm.Store;
        _sync = _vm.ReadOxidizedFeedSync();

        if (ints is null || store is null) { _heading.Text = "Open a data source first."; _save.IsEnabled = false; return; }
        var feed = ints.OxidizedFeedInfo?.PublicKey is { Length: > 0 };
        _heading.Text = feed
            ? "Tick the SSH entries Oxidized should back up. The RemoteMan server gives Oxidized exactly this list."
            : ints.IsLocalSource
                ? "Oxidized's device list comes from the RemoteMan server, and this data source is a local file."
                : "This data source's server doesn't offer Oxidized a device list yet.";
        _subHeading.Text = feed
            ? (_canChange
                ? "Changes reach Oxidized when it reloads its list; RemoteMan asks it to after saving. Devices Oxidized already has keep their name, so their history carries on."
                : "Only admins can change what goes to Oxidized. " + (ints.WhyNotChangeable ?? ""))
            : "It needs the RemoteMan server in Docker, updated to this version (docker compose pull && docker compose up -d on each server).";
        _save.IsEnabled = _canChange;

        // Ticks the person changed but hasn't saved survive a change of options.
        var ticks = keepTicks ? _rows.ToDictionary(r => r.Item?.Entry.Id.ToString() ?? "dev:" + r.Name, r => r.IsChecked) : null;
        var plan = OxidizedFeed.Plan(store.Entries, Options, _sync.Links, snap, _sync.Choice(_autoAddBox.IsChecked == true), _models);
        var rows = new List<Row>();
        foreach (var i in plan)
        {
            var on = i.State is OxidizedFeedState.InOxidized or OxidizedFeedState.Missing;
            if (ticks?.TryGetValue(i.Entry.Id.ToString(), out var t) == true && i.State != OxidizedFeedState.LeftOut) on = t;
            rows.Add(new Row(this, i, null, on));
        }
        foreach (var k in _sync.Keep)
        {
            var on = ticks?.TryGetValue("dev:" + k.Name, out var t) != true || t;
            rows.Add(new Row(this, null, null, on) { Kept = k, Only = snap?.Nodes.FirstOrDefault(n => string.Equals(n.Name, k.Name, StringComparison.OrdinalIgnoreCase)) });
        }
        if (snap is not null)
            foreach (var n in OxidizedFeed.OnlyInOxidized(snap, plan, _sync.Keep))
                rows.Add(new Row(this, null, n, ticks?.TryGetValue("dev:" + n.Name, out var t) == true && t));
        _rows = rows.OrderBy(r => r.IsDevice ? 1 : 0).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Filter();
    }

    private void OnRowTicked()
    {
        if (_loading || _bulk || !_ready) return;
        UpdateCounts();
        _status.Text = "Not saved yet";
    }

    private void OnModelPicked()
    {
        if (_loading || _bulk || !_ready) return;
        _status.Text = "Not saved yet";
    }

    private IEnumerable<Row> Shown()
    {
        var show = (_showBox.SelectedItem as Choice<Show>)?.Value ?? Show.All;
        var q = (_search.Text ?? "").Trim();
        return _rows.Where(r => show switch
            {
                Show.Missing => !r.IsDevice && r.CanCheck && r.IsChecked && !r.InOxidized,
                Show.InOxidized => r.InOxidized && r.IsChecked,
                Show.NotSent => !r.IsDevice && !r.IsChecked,
                Show.OnlyInOxidized => r.IsDevice,
                _ => true,
            })
            .Where(r => q.Length == 0 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Address.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void Filter()
    {
        if (_loading) return;
        var shown = Shown().ToList();
        _list.Children.Clear();
        foreach (var r in shown) _list.Children.Add(r.View);
        _empty.IsVisible = shown.Count == 0;
        _empty.Text = _rows.Count == 0 ? "There are no SSH entries yet." : "Nothing matches.";
        UpdateCounts();
    }

    private void UpdateCounts()
    {
        var entries = _rows.Where(r => !r.IsDevice).ToList();
        var sent = entries.Count(r => r.CanCheck && r.IsChecked);
        var missing = entries.Count(r => r.CanCheck && r.IsChecked && !r.InOxidized);
        var devices = _rows.Count(r => r.IsDevice);
        _counts.Text = $"{sent} of {entries.Count} SSH entries go to Oxidized" +
            (HasSnapshot ? $", {missing} of them missing now" : ", Oxidized hasn't answered yet") +
            (devices > 0 ? $". {devices} device{(devices == 1 ? "" : "s")} only in Oxidized." : ".");
        var shown = Shown().Where(r => r.CanCheck).ToList();
        _headerTick.IsChecked = shown.Count == 0 ? false : shown.All(r => r.IsChecked) ? true : shown.Any(r => r.IsChecked) ? null : false;
    }

    private void TickShown(bool on)
    {
        _bulk = true;
        try { foreach (var r in Shown().Where(r => r.CanCheck).ToList()) r.IsChecked = on; }
        finally { _bulk = false; }
        UpdateCounts();
        _status.Text = "Not saved yet";
    }

    private void BulkModel()
    {
        var v = (_bulkModel.Text ?? "").Trim();
        if (v.Length == 0) { _status.Text = "Pick a model first"; return; }
        var rows = Shown().Where(r => r.CanPickModel && r.IsChecked).ToList();
        _bulk = true;
        try { foreach (var r in rows) r.ModelPick = v; }
        finally { _bulk = false; }
        var shown = v.StartsWith("auto", StringComparison.OrdinalIgnoreCase) ? "auto" : v.ToLowerInvariant();
        _status.Text = rows.Count == 0 ? "No ticked entries shown" : $"Model {shown} set on {rows.Count} entr{(rows.Count == 1 ? "y" : "ies")}. Not saved yet";
    }

    private void OnOptionChanged()
    {
        if (_loading || !_ready) return;
        Rebuild(keepTicks: true);
        _status.Text = "Not saved yet";
    }

    private async Task SaveAsync()
    {
        if (_vm.Integrations is not { } ints) return;
        _save.IsEnabled = false;
        _status.Text = "Saving…";
        try
        {
            var o = Options;
            var cfg = System.Text.Json.JsonSerializer.Deserialize<OxidizedConfig>(System.Text.Json.JsonSerializer.Serialize(ints.Oxidized))!;
            cfg.FeedGroup = o.Group.ToString();
            cfg.FeedDefaultModel = string.IsNullOrWhiteSpace(o.DefaultModel) ? null : o.DefaultModel;
            cfg.FeedExcludeTag = string.IsNullOrWhiteSpace(o.LeaveOutTag) ? null : o.LeaveOutTag;
            cfg.FeedSendLogins = o.SendLogins;
            cfg.FeedAutoAdd = _autoAddBox.IsChecked == true;
            if (System.Text.Json.JsonSerializer.Serialize(cfg) != System.Text.Json.JsonSerializer.Serialize(ints.Oxidized))
                await ints.SaveOxidizedAsync(cfg, null);

            var entries = _rows.Where(r => r.Item is { State: not OxidizedFeedState.LeftOut }).ToList();
            var kept = _rows.Where(r => r.IsDevice && r.IsChecked)
                .Select(r => r.Kept ?? new OxidizedKeptNode { Name = r.Only!.Name, Group = r.Only.Group, Ip = r.Only.Ip, Model = r.Only.Model }).ToList();
            await _vm.SaveOxidizedChoiceAsync(
                entries.Where(r => !r.IsChecked).Select(r => r.Item!.Entry.Id),
                entries.Where(r => r.IsChecked).Select(r => r.Item!.Entry.Id),
                kept,
                _models.Where(kv => _rows.Any(r => r.Item is { } i && OxidizedFeed.IdKey(i.Entry.Id) == kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value));
            _models = new(_vm.ReadOxidizedFeedSync().Models, StringComparer.OrdinalIgnoreCase);
            var note = await _vm.SyncOxidizedFeedAsync();
            _status.Text = note is null || note == "Oxidized device list updated" ? "Saved. Oxidized picks it up on its next reload." : note;
            Rebuild(keepTicks: false);
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _save.IsEnabled = _canChange; }
    }

    private async Task ReloadAsync()
    {
        _reload.IsEnabled = false;
        _status.Text = "Asking Oxidized to reload…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            using (var client = await _vm.ConnectOxidizedAsync(cts.Token)) await client.ReloadAsync(cts.Token);
            await Task.Delay(1500, cts.Token);
            await _vm.RefreshOxidizedAsync(cts.Token);
            _status.Text = "Oxidized read its device list again";
            Rebuild(keepTicks: true);
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _reload.IsEnabled = true; }
    }
}
