using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RemoteMan.App.Services;
using RemoteMan.Core.Terminal;

namespace RemoteMan.App.Views;

/// <summary>
/// More > Theme: the shading level, then a card per colour theme, each with a small picture of the app drawn in that theme's colours
/// (tree with a selected row, a tab, a button). Picking one and pressing Apply returns its id.
/// Below them, terminal text highlighting: a preset, per-rule switches and a live preview.
/// </summary>
public sealed class ThemeWindow : Window
{
    private readonly Dictionary<string, Border> _cards = new();
    private string _picked;

    private Shading _shading;
    private readonly Dictionary<Shading, Button> _shadingButtons = new();

    private string _hlPreset;
    private readonly Dictionary<string, bool> _hlOverrides;
    private readonly string _hlInitial;
    private readonly Dictionary<string, Button> _hlButtons = new();
    private readonly Dictionary<string, CheckBox> _hlChecks = new();
    private TextBlock? _hlDescription;
    private WrapPanel? _hlRules;
    private IReadOnlyList<HighlightRule>? _hlRulesFor;
    private StackPanel? _hlPreview;
    private bool _hlUpdating;

    /// <summary>The terminal highlighting preset picked.</summary>
    public string PickedHighlight => _hlPreset;

    /// <summary>Rules switched on or off on top of the preset.</summary>
    public IReadOnlyDictionary<string, bool> PickedHighlightOverrides => _hlOverrides;

    /// <summary>The highlighting differs from what it was when the window opened.</summary>
    public bool HighlightChanged => HighlightKey() != _hlInitial;

    /// <summary>The theme picked when Apply was pressed.</summary>
    public string Picked => _picked;

    /// <summary>The shading picked when Apply was pressed.</summary>
    public Shading PickedShading => _shading;

    public ThemeWindow(string currentId, Shading currentShading)
    {
        _picked = Themes.Find(currentId).Id;
        _shading = currentShading;
        _hlPreset = TerminalPrefs.HighlightPreset;
        _hlOverrides = TerminalPrefs.HighlightOverrides();
        _hlInitial = HighlightKey();
        Title = "Theme";
        Width = 860; Height = 720; MinWidth = 520; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        if (TryFindResource("RemoteManWindow") is Style ws) Style = ws;

        var root = new DockPanel();

        var footer = new Border { Padding = new Thickness(12, 8, 12, 8), BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "Header");
        footer.SetResourceReference(Border.BorderBrushProperty, "Border");
        DockPanel.SetDock(footer, Dock.Bottom);
        var bar = new DockPanel { LastChildFill = false };
        var note = new TextBlock { Text = "RemoteMan restarts to apply a new theme or shading; your open tabs can be reopened. Terminal highlighting applies right away.", VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Faint");
        bar.Children.Add(note);
        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true, Margin = new Thickness(6, 0, 0, 0) };
        var apply = new Button { Content = "Apply", MinWidth = 76, IsDefault = true };
        if (TryFindResource("PrimaryButton") is Style primary) apply.Style = primary;
        apply.Click += (_, _) => { DialogResult = true; };
        DockPanel.SetDock(cancel, Dock.Right); DockPanel.SetDock(apply, Dock.Right);
        bar.Children.Add(cancel); bar.Children.Add(apply);
        footer.Child = bar;
        root.Children.Add(footer);

        // Shading: Flat / Subtle / Raised, above the theme cards.
        var shadingRow = new DockPanel { Margin = new Thickness(16, 14, 16, 2) };
        var label = new TextBlock { Text = "Shading", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextStrong");
        shadingRow.Children.Add(label);
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (level, text, tip) in new[]
                 {
                     (Shading.Flat, "Flat", "Solid fills and thin borders, no shadows"),
                     (Shading.Subtle, "Subtle", "A faint light on buttons and cards, soft shadows along the panels"),
                     (Shading.Raised, "Raised", "Stronger light and shadow; controls clearly stand off the background"),
                 })
        {
            var b = new Button { Content = text, MinWidth = 76, Height = 26, Margin = new Thickness(0, 0, 6, 0), ToolTip = tip };
            b.Click += (_, _) => { _shading = level; HighlightShading(); };
            _shadingButtons[level] = b;
            choices.Children.Add(b);
        }
        shadingRow.Children.Add(choices);
        var hint = new TextBlock { Text = "Light and shadow on buttons, fields, cards and panels. Works with every theme.", FontSize = 11,
                                   VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 0, 0, 0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Faint");
        shadingRow.Children.Add(hint);

        var cards = new WrapPanel { Margin = new Thickness(10) };
        foreach (var t in Themes.All) cards.Children.Add(Card(t));
        var themeLabel = new TextBlock { Text = "Theme", FontWeight = FontWeights.SemiBold, Margin = new Thickness(16, 12, 16, 0) };
        themeLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextStrong");
        var stack = new StackPanel();
        stack.Children.Add(shadingRow);
        stack.Children.Add(themeLabel);
        stack.Children.Add(cards);
        stack.Children.Add(HighlightSection());
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack };
        scroll.SetResourceReference(BackgroundProperty, "Panel");
        root.Children.Add(scroll);

        Content = root;
        Highlight();
        HighlightShading();
        RefreshHighlighting();
    }

    // ---------------- terminal text highlighting ----------------

    private string HighlightKey() => _hlPreset + "|" + string.Join(",", _hlOverrides.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));

    private static readonly string[] SampleLines =
    [
        "Dec  9 10:48:01 core-sw1 %LINK-3-UPDOWN: Interface GigabitEthernet1/0/24, changed state to down",
        "2026-12-09 10:48:02 INFO  connected to 10.0.20.5:22 in 182ms",
        "2026-12-09 10:48:03 WARNING retrying https://nas.lab.local/api (attempt 2)",
        "2026-12-09 10:48:04 ERROR failed to open /var/log/app.log: permission denied",
        "Gi1/0/1   uplink-fw   connected    10   a-full  a-1000",
        "Gi1/0/2               notconnect   20   auto    auto",
        "ether 00:1a:2b:3c:4d:5e  inet6 fe80::1/64   [  OK  ] Started nginx",
        "! uplink to core",
        "interface Gi1/0/24",
        " switchport mode trunk",
        " no shutdown",
    ];

    private FrameworkElement HighlightSection()
    {
        var section = new StackPanel { Margin = new Thickness(16, 6, 16, 16) };
        var title = new TextBlock { Text = "Terminal text highlighting", FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextStrong");
        section.Children.Add(title);
        var hint = new TextBlock
        {
            Text = "Colours errors, warnings, addresses, paths and network-gear output in SSH, Telnet and serial terminals as it arrives. " +
                   "Text a program already colours, and full-screen programs like vim or htop, are left as they are.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8),
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Faint");
        section.Children.Add(hint);

        var presets = new WrapPanel();
        foreach (var p in TerminalHighlight.Presets)
        {
            var b = new Button { Content = p.Name, MinWidth = 76, Height = 26, Margin = new Thickness(0, 0, 6, 6), ToolTip = p.Description, Padding = new Thickness(10, 0, 10, 0) };
            b.Click += (_, _) => { _hlPreset = p.Name; _hlOverrides.Clear(); RefreshHighlighting(); };
            _hlButtons[p.Name] = b;
            presets.Children.Add(b);
        }
        section.Children.Add(presets);
        _hlDescription = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        _hlDescription.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        section.Children.Add(_hlDescription);

        // Preview: sample output in the default terminal colours, coloured by the rules that are on.
        _hlPreview = new StackPanel();
        var preview = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x17)), Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Child = _hlPreview, Margin = new Thickness(0, 0, 0, 10),
        };
        preview.SetResourceReference(Border.BorderBrushProperty, "Border");
        section.Children.Add(preview);

        // One switch per rule, with its colour. Rebuilt when the preset brings its own rules (MobaXterm).
        _hlRules = new WrapPanel();
        section.Children.Add(_hlRules);
        return section;
    }

    private void BuildRuleChecks(HighlightPreset preset)
    {
        if (_hlRules is null || ReferenceEquals(_hlRulesFor, preset.Available)) return;
        _hlRulesFor = preset.Available;
        _hlRules.Children.Clear();
        _hlChecks.Clear();
        foreach (var r in preset.Available)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = HexBrush(r.Preview), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = r.Name, VerticalAlignment = VerticalAlignment.Center });
            var check = new CheckBox { Content = row, Width = 230, Margin = new Thickness(0, 0, 8, 6), ToolTip = "For example: " + r.Example };
            check.Checked += (_, _) => Toggle(r.Id, true);
            check.Unchecked += (_, _) => Toggle(r.Id, false);
            _hlChecks[r.Id] = check;
            _hlRules.Children.Add(check);
        }
    }

    private void Toggle(string id, bool on)
    {
        if (_hlUpdating) return;
        var inPreset = TerminalHighlight.FindPreset(_hlPreset).OnByDefault.Contains(id);
        if (on == inPreset) _hlOverrides.Remove(id); else _hlOverrides[id] = on;
        RefreshHighlighting();
    }

    private void RefreshHighlighting()
    {
        var preset = TerminalHighlight.FindPreset(_hlPreset);
        var primary = TryFindResource("PrimaryButton") as Style;
        foreach (var (name, b) in _hlButtons)
        {
            if (name == preset.Name && primary is not null) b.Style = primary;
            else b.ClearValue(StyleProperty);
        }
        if (_hlDescription is not null)
            _hlDescription.Text = preset.Description + (_hlOverrides.Count > 0 ? " You changed some rules below; pick the preset again to go back to its own." : "");

        var enabled = TerminalHighlight.Enabled(preset.Name, _hlOverrides);
        BuildRuleChecks(preset);
        _hlUpdating = true;
        foreach (var (id, check) in _hlChecks) check.IsChecked = enabled.Any(r => r.Id == id);
        _hlUpdating = false;

        if (_hlPreview is null) return;
        _hlPreview.Children.Clear();
        var plain = HexBrush("#DDE1E6");
        foreach (var line in SampleLines)
        {
            var tb = new TextBlock { FontFamily = new FontFamily("Consolas, Courier New"), FontSize = 12, Foreground = plain, TextWrapping = TextWrapping.NoWrap };
            var pos = 0;
            foreach (var (start, length, rule) in TerminalHighlight.Spans(line, enabled))
            {
                if (start > pos) tb.Inlines.Add(new System.Windows.Documents.Run(line[pos..start]));
                var run = new System.Windows.Documents.Run(line.Substring(start, length)) { Foreground = HexBrush(rule.Preview) };
                if (rule.Bold) run.FontWeight = FontWeights.Bold;
                if (rule.Underline) run.TextDecorations = TextDecorations.Underline;
                tb.Inlines.Add(run);
                pos = start + length;
            }
            if (pos < line.Length) tb.Inlines.Add(new System.Windows.Documents.Run(line[pos..]));
            _hlPreview.Children.Add(tb);
        }
    }

    private static SolidColorBrush HexBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private void HighlightShading()
    {
        var primary = TryFindResource("PrimaryButton") as Style;
        foreach (var (level, b) in _shadingButtons)
        {
            if (level == _shading && primary is not null) b.Style = primary;
            else b.ClearValue(StyleProperty);
        }
    }

    private Border Card(ThemeDef t)
    {
        var c = Services.Themes.Resolve(t);
        SolidColorBrush B(string k) { var b = new SolidColorBrush(c[k]); b.Freeze(); return b; }

        var mini = MiniPreview(t);
        var preview = new Border { BorderBrush = B("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Child = mini, ClipToBounds = true };


        // Swatches: background, panels, accent, links.
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var k in new[] { "Bg", "Panel", "SelectRow", "Link", "Accent" })
            swatches.Children.Add(new Border { Width = k == "Accent" ? 28 : 14, Height = 8, Background = B(k) });

        var name = new TextBlock { Text = t.Name, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextStrong");
        var desc = new TextBlock { Text = t.Description, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 2, 0, 0) };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var body = new StackPanel();
        body.Children.Add(preview);
        body.Children.Add(swatches);
        body.Children.Add(name);
        body.Children.Add(desc);
        if (t.Id == Themes.Current?.Id)
        {
            var now = new TextBlock { Text = "In use", FontSize = 10.5, Margin = new Thickness(0, 4, 0, 0) };
            now.SetResourceReference(TextBlock.ForegroundProperty, "Faint");
            body.Children.Add(now);
        }

        var card = new Border
        {
            Width = 252, Margin = new Thickness(6), Padding = new Thickness(10), CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1), Child = body, Cursor = Cursors.Hand, Focusable = true, Tag = t.Id,
        };
        card.SetResourceReference(Border.BackgroundProperty, "Bg");
        System.Windows.Automation.AutomationProperties.SetName(card, t.Name);
        card.MouseLeftButtonUp += (_, _) => Pick(t.Id);
        card.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) { Pick(t.Id); DialogResult = true; } };
        card.KeyDown += (_, e) => { if (e.Key is Key.Space) { Pick(t.Id); e.Handled = true; } };
        _cards[t.Id] = card;
        return card;
    }

    /// <summary>A tiny picture of the app in the theme's colours: title strip, tree with one selected row, a tab and two buttons. Also used by the setup window.</summary>
    public static Grid MiniPreview(ThemeDef t)
    {
        var c = Services.Themes.Resolve(t);
        SolidColorBrush B(string k) { var b = new SolidColorBrush(c[k]); b.Freeze(); return b; }

        // A tiny window: title strip, tree on the left with one selected row, a tab and a button on the right.
        var mini = new Grid { Height = 96, Background = B("Bg"), ClipToBounds = true };
        mini.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
        mini.RowDefinitions.Add(new RowDefinition());
        mini.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        mini.ColumnDefinitions.Add(new ColumnDefinition());

        var titleBar = new Border { Background = B("Header"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 0, 1) };
        var mark = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = B("Accent"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(5, 0, 0, 0) };
        titleBar.Child = mark;
        Grid.SetColumnSpan(titleBar, 2);
        mini.Children.Add(titleBar);

        var tree = new StackPanel { Background = B("Panel") };
        var treeBorder = new Border { BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 1, 0), Child = tree };
        Grid.SetRow(treeBorder, 1);
        mini.Children.Add(treeBorder);
        for (var i = 0; i < 6; i++)
        {
            var selected = i == 2;
            var row = new Border
            {
                Height = 11, Margin = new Thickness(0, i == 0 ? 3 : 0, 0, 0),
                Background = selected ? B("SelectRow") : Brushes.Transparent,
                BorderBrush = selected ? B("Accent") : Brushes.Transparent, BorderThickness = new Thickness(2, 0, 0, 0),
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(i is 0 or 4 ? 3 : 10, 0, 0, 0) };
            line.Children.Add(new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(1), Background = i is 0 or 4 ? B("FolderIcon") : B("EntryIcon") });
            line.Children.Add(new Border { Width = 24 + (i * 7 % 18), Height = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(4, 0, 0, 0), Background = selected ? B("TextStrong") : B("Muted"), Opacity = selected ? 1 : 0.7 });
            row.Child = line;
            tree.Children.Add(row);
        }

        var work = new DockPanel { Background = B("Work") };
        Grid.SetRow(work, 1); Grid.SetColumn(work, 1);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Height = 13, Background = B("Panel") };
        DockPanel.SetDock(tabs, Dock.Top);
        var tab = new Border { Width = 46, Background = B("Bg"), BorderBrush = B("Accent"), BorderThickness = new Thickness(0, 2, 0, 0) };
        tab.Child = new Border { Width = 26, Height = 3, CornerRadius = new CornerRadius(1.5), Background = B("TextStrong"), VerticalAlignment = VerticalAlignment.Center };
        tabs.Children.Add(tab);
        tabs.Children.Add(new Border { Width = 40, Child = new Border { Width = 22, Height = 3, CornerRadius = new CornerRadius(1.5), Background = B("Faint"), VerticalAlignment = VerticalAlignment.Center } });
        work.Children.Add(tabs);
        var pane = new Grid { Background = B("Bg") };
        var lines = new StackPanel { Margin = new Thickness(8, 8, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        lines.Children.Add(new Border { Width = 70, Height = 4, CornerRadius = new CornerRadius(2), Background = B("TextStrong"), HorizontalAlignment = HorizontalAlignment.Left });
        lines.Children.Add(new Border { Width = 96, Height = 3, CornerRadius = new CornerRadius(1.5), Background = B("Muted"), Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) });
        lines.Children.Add(new Border { Width = 54, Height = 3, CornerRadius = new CornerRadius(1.5), Background = B("Link"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 0) });
        pane.Children.Add(lines);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 7, 7) };
        buttons.Children.Add(new Border { Width = 26, Height = 11, CornerRadius = new CornerRadius(2), Background = B("Button"), BorderBrush = B("ButtonBorder"), BorderThickness = new Thickness(1) });
        buttons.Children.Add(new Border { Width = 26, Height = 11, CornerRadius = new CornerRadius(2), Background = B("AccentDim"), BorderBrush = B("Accent"), BorderThickness = new Thickness(1), Margin = new Thickness(4, 0, 0, 0) });
        pane.Children.Add(buttons);
        work.Children.Add(pane);
        mini.Children.Add(work);
        return mini;
    }

    private void Pick(string id)
    {
        _picked = id;
        Highlight();
    }

    private void Highlight()
    {
        foreach (var (id, card) in _cards)
            card.SetResourceReference(Border.BorderBrushProperty, id == _picked ? "Accent" : "Border");
    }
}
