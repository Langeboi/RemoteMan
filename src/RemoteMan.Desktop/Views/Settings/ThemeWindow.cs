using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.Services;
using RemoteMan.Core.Terminal;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Settings;

/// <summary>
/// ☰ > Theme: the shading level, then a card per colour theme, each with a small picture of the app drawn in that theme's colours
/// (tree with a selected row, a tab, a button). Picking one and pressing Apply returns its id.
/// Below them, terminal text highlighting: a preset, per-rule switches and a live preview. Same as on Windows.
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

    public string PickedHighlight => _hlPreset;
    public IReadOnlyDictionary<string, bool> PickedHighlightOverrides => _hlOverrides;
    public bool HighlightChanged => HighlightKey() != _hlInitial;
    public string Picked => _picked;
    public Shading PickedShading => _shading;

    public ThemeWindow() : this(ThemeCatalog.DefaultId, Shading.Subtle) { }

    public ThemeWindow(string currentId, Shading currentShading)
    {
        _picked = ThemeCatalog.Find(currentId).Id;
        _shading = currentShading;
        _hlPreset = TerminalPrefs.HighlightPreset;
        _hlOverrides = TerminalPrefs.HighlightOverrides();
        _hlInitial = HighlightKey();
        Title = "Theme";
        Width = 860; Height = 720; MinWidth = 520; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new DockPanel();
        var faint = AvaloniaThemes.GetBrush("Faint");

        var bar = new DockPanel();
        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true, Margin = new Thickness(6, 0, 0, 0) };
        var apply = new Button { Content = "Apply", MinWidth = 76, IsDefault = true };
        apply.Classes.Add("accent");
        apply.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        DockPanel.SetDock(cancel, Dock.Right); DockPanel.SetDock(apply, Dock.Right);
        bar.Children.Add(cancel); bar.Children.Add(apply);
        bar.Children.Add(new TextBlock
        {
            Text = "RemoteMan restarts to apply a new theme or shading; your open tabs can be reopened. Terminal highlighting applies right away.",
            VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Foreground = faint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0),
        });
        var footer = new Border
        {
            Padding = new Thickness(12, 8), BorderThickness = new Thickness(0, 1, 0, 0), Child = bar,
            Background = AvaloniaThemes.GetBrush("Header"), BorderBrush = AvaloniaThemes.GetBrush("Border"),
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var shadingRow = new DockPanel { Margin = new Thickness(16, 14, 16, 2) };
        shadingRow.Children.Add(Strong("Shading", new Thickness(0, 0, 12, 0)));
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (level, text, tip) in new[]
                 {
                     (Shading.Flat, "Flat", "Solid fills and thin borders, no shadows"),
                     (Shading.Subtle, "Subtle", "A faint light on buttons and cards, soft shadows along the panels"),
                     (Shading.Raised, "Raised", "Stronger light and shadow; controls clearly stand off the background"),
                 })
        {
            var b = new Button { Content = text, MinWidth = 76, Margin = new Thickness(0, 0, 6, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => { _shading = level; HighlightShading(); };
            _shadingButtons[level] = b;
            choices.Children.Add(b);
        }
        DockPanel.SetDock(choices, Dock.Left);
        shadingRow.Children.Add(choices);
        shadingRow.Children.Add(new TextBlock
        {
            Text = "Light and shadow on buttons, fields, cards and panels. Works with every theme.", FontSize = 11, Foreground = faint,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 0, 0, 0),
        });
        foreach (var c in shadingRow.Children.Take(1)) DockPanel.SetDock(c, Dock.Left);

        var cards = new WrapPanel { Margin = new Thickness(10) };
        foreach (var t in ThemeCatalog.All) cards.Children.Add(Card(t));
        var stack = new StackPanel();
        stack.Children.Add(shadingRow);
        stack.Children.Add(Strong("Theme", new Thickness(16, 12, 16, 0)));
        stack.Children.Add(cards);
        stack.Children.Add(HighlightSection());
        var scroll = new ScrollViewer { Content = stack, Background = AvaloniaThemes.GetBrush("Panel") };
        SmoothScroll.SetIsEnabled(scroll, true);
        root.Children.Add(scroll);

        Content = root;
        Highlight();
        HighlightShading();
        RefreshHighlighting();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
    }

    private static TextBlock Strong(string text, Thickness margin) => new()
    {
        Text = text, FontWeight = FontWeight.SemiBold, Margin = margin, VerticalAlignment = VerticalAlignment.Center,
        Foreground = AvaloniaThemes.GetBrush("TextStrong"),
    };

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

    private Control HighlightSection()
    {
        var section = new StackPanel { Margin = new Thickness(16, 6, 16, 16) };
        section.Children.Add(Strong("Terminal text highlighting", new Thickness(0)));
        section.Children.Add(new TextBlock
        {
            Text = "Colours errors, warnings, addresses, paths and network-gear output in SSH, Telnet and serial terminals as it arrives. " +
                   "Text a program already colours, and full-screen programs like vim or htop, are left as they are.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8), Foreground = AvaloniaThemes.GetBrush("Faint"),
        });

        var presets = new WrapPanel();
        foreach (var p in TerminalHighlight.Presets)
        {
            var b = new Button { Content = p.Name, MinWidth = 76, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 3), HorizontalContentAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(b, p.Description);
            b.Click += (_, _) => { _hlPreset = p.Name; _hlOverrides.Clear(); RefreshHighlighting(); };
            _hlButtons[p.Name] = b;
            presets.Children.Add(b);
        }
        section.Children.Add(presets);
        _hlDescription = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), Foreground = AvaloniaThemes.GetBrush("Muted") };
        section.Children.Add(_hlDescription);

        _hlPreview = new StackPanel();
        section.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x17)), Padding = new Thickness(10, 8),
            CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Child = _hlPreview, Margin = new Thickness(0, 0, 0, 10),
            BorderBrush = AvaloniaThemes.GetBrush("Border"), ClipToBounds = true,
        });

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
            var check = new CheckBox { Content = row, Width = 230, Margin = new Thickness(0, 0, 8, 2) };
            ToolTip.SetTip(check, "For example: " + r.Example);
            var id = r.Id;
            check.IsCheckedChanged += (_, _) => Toggle(id, check.IsChecked == true);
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
        foreach (var (name, b) in _hlButtons) b.Classes.Set("accent", name == preset.Name);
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
        var mono = new FontFamily("Cascadia Mono, DejaVu Sans Mono, Liberation Mono, monospace");
        foreach (var line in SampleLines)
        {
            var tb = new TextBlock { FontFamily = mono, FontSize = 12, Foreground = plain, TextWrapping = TextWrapping.NoWrap };
            var inlines = new InlineCollection();
            var pos = 0;
            foreach (var (start, length, rule) in TerminalHighlight.Spans(line, enabled))
            {
                if (start > pos) inlines.Add(new Run(line[pos..start]));
                var run = new Run(line.Substring(start, length)) { Foreground = HexBrush(rule.Preview) };
                if (rule.Bold) run.FontWeight = FontWeight.Bold;
                if (rule.Underline) run.TextDecorations = TextDecorations.Underline;
                inlines.Add(run);
                pos = start + length;
            }
            if (pos < line.Length) inlines.Add(new Run(line[pos..]));
            tb.Inlines = inlines;
            _hlPreview.Children.Add(tb);
        }
    }

    private static SolidColorBrush HexBrush(string hex) => new(Color.Parse(hex));

    private void HighlightShading()
    {
        foreach (var (level, b) in _shadingButtons) b.Classes.Set("accent", level == _shading);
    }

    private Border Card(ThemeDef t)
    {
        var c = t.Resolve();
        IBrush B(string k) => new SolidColorBrush(AvaloniaThemes.ToColor(c[k]));

        var preview = new Border { BorderBrush = B("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Child = MiniPreview(t), ClipToBounds = true };
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var k in new[] { "Bg", "Panel", "SelectRow", "Link", "Accent" })
            swatches.Children.Add(new Border { Width = k == "Accent" ? 28 : 14, Height = 8, Background = B(k) });

        var body = new StackPanel();
        body.Children.Add(preview);
        body.Children.Add(swatches);
        body.Children.Add(Strong(t.Name, new Thickness(0, 8, 0, 0)));
        body.Children.Add(new TextBlock { Text = t.Description, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 2, 0, 0), Foreground = AvaloniaThemes.GetBrush("Muted") });
        if (t.Id == AvaloniaThemes.Current.Id)
            body.Children.Add(new TextBlock { Text = "In use", FontSize = 10.5, Margin = new Thickness(0, 4, 0, 0), Foreground = AvaloniaThemes.GetBrush("Faint") });

        var card = new Border
        {
            Width = 252, Margin = new Thickness(6), Padding = new Thickness(10), CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1), Child = body, Cursor = new Cursor(StandardCursorType.Hand), Focusable = true,
            Background = AvaloniaThemes.GetBrush("Bg"),
        };
        Avalonia.Automation.AutomationProperties.SetName(card, t.Name);
        card.PointerPressed += (_, e) =>
        {
            Pick(t.Id);
            if (e.ClickCount == 2) Close(true);
        };
        card.KeyDown += (_, e) => { if (e.Key is Key.Space) { Pick(t.Id); e.Handled = true; } };
        _cards[t.Id] = card;
        return card;
    }

    /// <summary>A tiny picture of the app in the theme's colours: title strip, tree with one selected row, a tab and two buttons.</summary>
    public static Grid MiniPreview(ThemeDef t)
    {
        var c = t.Resolve();
        IBrush B(string k) => new SolidColorBrush(AvaloniaThemes.ToColor(c[k]));

        var mini = new Grid { Height = 96, Background = B("Bg"), ClipToBounds = true, RowDefinitions = new RowDefinitions("14,*"), ColumnDefinitions = new ColumnDefinitions("78,*") };
        var titleBar = new Border
        {
            Background = B("Header"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = B("Accent"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(5, 0, 0, 0) },
        };
        Grid.SetColumnSpan(titleBar, 2);
        mini.Children.Add(titleBar);

        var tree = new StackPanel { Background = B("Panel") };
        var treeBorder = new Border { BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 1, 0), Child = tree };
        Grid.SetRow(treeBorder, 1);
        mini.Children.Add(treeBorder);
        for (var i = 0; i < 6; i++)
        {
            var selected = i == 2;
            var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(i is 0 or 4 ? 3 : 10, 0, 0, 0) };
            line.Children.Add(new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(1), Background = i is 0 or 4 ? B("FolderIcon") : B("EntryIcon") });
            line.Children.Add(new Border { Width = 24 + (i * 7 % 18), Height = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(4, 0, 0, 0), Background = selected ? B("TextStrong") : B("Muted"), Opacity = selected ? 1 : 0.7 });
            tree.Children.Add(new Border
            {
                Height = 11, Margin = new Thickness(0, i == 0 ? 3 : 0, 0, 0), Child = line,
                Background = selected ? B("SelectRow") : Brushes.Transparent,
                BorderBrush = selected ? B("Accent") : Brushes.Transparent, BorderThickness = new Thickness(2, 0, 0, 0),
            });
        }

        var work = new DockPanel { Background = B("Work") };
        Grid.SetRow(work, 1); Grid.SetColumn(work, 1);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Height = 13, Background = B("Panel") };
        DockPanel.SetDock(tabs, Dock.Top);
        tabs.Children.Add(new Border
        {
            Width = 46, Background = B("Bg"), BorderBrush = B("Accent"), BorderThickness = new Thickness(0, 2, 0, 0),
            Child = new Border { Width = 26, Height = 3, CornerRadius = new CornerRadius(1.5), Background = B("TextStrong"), VerticalAlignment = VerticalAlignment.Center },
        });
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
            card.BorderBrush = AvaloniaThemes.GetBrush(id == _picked ? "Accent" : "Border");
    }
}
