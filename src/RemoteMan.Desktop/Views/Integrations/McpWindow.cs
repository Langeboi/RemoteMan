using System.Collections.Specialized;
using System.ComponentModel;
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
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using Rectangle = Avalonia.Controls.Shapes.Rectangle;

namespace RemoteMan.Desktop.Views.Integrations;

/// <summary>
/// The AI apps box under the title bar's AI button: switch MCP on or off, connect an AI app, set what it may do,
/// and see what it did. A small borderless window (not a popup) so it can take focus and stay open while you work.
/// </summary>
public sealed class McpWindow : Window
{
    private readonly McpViewModel _vm;
    private Control? _anchor;

    public McpWindow(McpViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        Title = "AI apps";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 640;
        WindowDecorations = Avalonia.Controls.WindowDecorations.BorderOnly;
        CanResize = false;
        ShowInTaskbar = false;
        Background = Ui.B("Panel");
        vm.ConfirmRestartClaude = () => Dialogs.Choose("Restart Claude Desktop?",
            "Claude Desktop is open. It has to close while RemoteMan is added, or it puts its old settings back when it quits. " +
            "RemoteMan closes it and opens it again. Your chats are kept.", ["Restart Claude Desktop", "Cancel"], this) == 0;
        Content = Build();
        KeyDown += (_, e) =>
        {
            var toggle = e.Key == Key.A && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift);
            if (toggle || e.Key == Key.Escape) { HideBox(); e.Handled = true; }
        };
        SizeChanged += (_, _) => Reposition();
        Closing += (_, e) => { e.Cancel = true; HideBox(); };
    }

    private static T Bind<T>(T control, AvaloniaProperty prop, string path, IValueConverter? conv = null, BindingMode mode = BindingMode.OneWay) where T : Control
    {
        control.Bind(prop, new Binding(path) { Mode = mode, Converter = conv });
        return control;
    }

    private static TextBlock Section(string text) => new() { Text = text, Foreground = Ui.B("Faint"), FontSize = 10.5, Margin = new Thickness(0, 16, 0, 6) };

    private Control Build()
    {
        var close = new Button { Content = "×", Classes = { "flat" }, FontSize = 16, Padding = new Thickness(8, 0) };
        ToolTip.SetTip(close, "Close (Esc)");
        AutomationProperties.SetName(close, "Close");
        close.Click += (_, _) => HideBox();
        DockPanel.SetDock(close, Dock.Right);
        var mcp = new Border
        {
            Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(5, 1), BorderThickness = new Thickness(1), BorderBrush = Ui.B("Border"),
            CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock { Text = "MCP", FontFamily = Ui.Mono, FontSize = 9.5, FontWeight = FontWeight.SemiBold, Foreground = Ui.B("Link") },
        };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = "AI apps", FontWeight = FontWeight.SemiBold, FontSize = 13, Foreground = Ui.B("TextStrong"), VerticalAlignment = VerticalAlignment.Center }, mcp } };
        var header = new Border
        {
            Height = 34, Background = Ui.B("Header"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel { Margin = new Thickness(12, 0, 4, 0), Children = { close, title } },
        };
        header.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        DockPanel.SetDock(header, Dock.Top);

        var body = new StackPanel { Margin = new Thickness(12) };

        // The switch
        var on = Bind(new CheckBox { VerticalContentAlignment = VerticalAlignment.Top, MinWidth = 0 }, ToggleButton.IsCheckedProperty, nameof(McpViewModel.Enabled), mode: BindingMode.TwoWay);
        AutomationProperties.SetName(on, "Let AI apps use RemoteMan");
        on.Content = new StackPanel
        {
            Margin = new Thickness(2, -1, 0, 0),
            Children =
            {
                new TextBlock { Text = "Let AI apps use RemoteMan", FontWeight = FontWeight.SemiBold, Foreground = Ui.B("TextStrong") },
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Foreground = Ui.B("Muted"),
                    Text = "Claude, VS Code and other MCP apps on this computer can look things up and work in your sessions. Only your user account can connect.",
                },
            },
        };
        body.Children.Add(new Border { Padding = new Thickness(10), Background = Ui.B("Bg"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Child = on });
        var live = new FuncValueConverter<bool, IBrush>(l => l ? Ui.B("Ok") : Ui.B("Faint"));
        var liveText = new FuncValueConverter<bool, IBrush>(l => l ? Ui.B("Ok") : Ui.B("Muted"));
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(2, 9, 0, 0),
            Children =
            {
                Bind(new Rectangle { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) }, Avalonia.Controls.Shapes.Shape.FillProperty, nameof(McpViewModel.IsLive), live),
                Bind(Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 350 }, TextBlock.TextProperty, nameof(McpViewModel.StatusText)), TextBlock.ForegroundProperty, nameof(McpViewModel.IsLive), liveText),
            },
        });

        // Connect an AI app
        body.Children.Add(Section("CONNECT AN AI APP"));
        var apps = new UniformGrid { Columns = 2 };
        if (McpClients.ClaudeDesktopConfigs().Count > 0)
            apps.Children.Add(AppButton("Add to Claude Desktop", "Writes its config for you", _vm.AddToClaudeDesktopCommand, "Adds RemoteMan to Claude Desktop's config file (a backup of it is kept)", accent: true));
        apps.Children.Add(AppButton("Copy for Claude Code", "claude mcp add … command", _vm.CopyClaudeCodeCommand, "Copies a claude mcp add command"));
        apps.Children.Add(AppButton("Copy for VS Code", "For .vscode/mcp.json", _vm.CopyVsCodeCommand));
        apps.Children.Add(AppButton("Copy JSON", "Cursor, LM Studio, others", _vm.CopyJsonCommand));
        body.Children.Add(apps);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0) };
        Bind(result, TextBlock.TextProperty, nameof(McpViewModel.SetupResult));
        Bind(result, TextBlock.ForegroundProperty, nameof(McpViewModel.SetupOk), new FuncValueConverter<bool, IBrush>(ok => ok ? Ui.B("Ok") : Ui.B("Bad")));
        Bind(result, IsVisibleProperty, nameof(McpViewModel.SetupResult), new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s)));
        body.Children.Add(result);
        var logs = new Button
        {
            Content = "Open Claude Desktop's logs", Classes = { "flat" }, Foreground = Ui.B("Link"), HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0), Margin = new Thickness(0, 4, 0, 0), Command = _vm.OpenClaudeLogsCommand,
        };
        Bind(logs, IsVisibleProperty, nameof(McpViewModel.CanOpenClaudeLogs));
        body.Children.Add(logs);

        // Permissions
        body.Children.Add(Section("WHAT AI APPS MAY DO"));
        var perms = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        void Put(Control c, int row, int col) { Grid.SetRow(c, row); Grid.SetColumn(c, col); perms.Children.Add(c); }
        var terminal = new ComboBox { Height = 26, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = _vm.TerminalOptions };
        terminal.ItemTemplate = new FuncDataTemplate<McpTerminalOption>((o, _) => new TextBlock { Text = o?.Label ?? "" }, false);
        Bind(terminal, SelectingItemsControl.SelectedItemProperty, nameof(McpViewModel.Terminal), mode: BindingMode.TwoWay);
        AutomationProperties.SetName(terminal, "Terminals");
        ToolTip.SetTip(terminal, "SSH, Telnet and serial sessions");
        Put(Ui.Muted("Terminals"), 0, 0); Put(terminal, 0, 1);
        var conn = Bind(new CheckBox { Content = "Open entries", Margin = new Thickness(0, 8, 0, 0), MinWidth = 0 }, ToggleButton.IsCheckedProperty, nameof(McpViewModel.OpenConnections), mode: BindingMode.TwoWay);
        var connLabel = Ui.Muted("Connections"); connLabel.Margin = new Thickness(0, 8, 0, 0);
        Put(connLabel, 1, 0); Put(conn, 1, 1);
        var cfg = Bind(new CheckBox { Margin = new Thickness(0, 8, 0, 0), MinWidth = 0, VerticalContentAlignment = VerticalAlignment.Top }, ToggleButton.IsCheckedProperty, nameof(McpViewModel.DeviceConfigs), mode: BindingMode.TwoWay);
        AutomationProperties.SetName(cfg, "Read Oxidized backups");
        cfg.Content = new StackPanel { Children = { new TextBlock { Text = "Read Oxidized backups" }, new TextBlock { Text = "Configs can hold password hashes and keys", Foreground = Ui.B("Faint"), FontSize = 11 } } };
        var cfgLabel = Ui.Muted("Device configs"); cfgLabel.Margin = new Thickness(0, 10, 0, 0); cfgLabel.VerticalAlignment = VerticalAlignment.Top;
        Put(cfgLabel, 2, 0); Put(cfg, 2, 1);
        body.Children.Add(perms);
        body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Foreground = Ui.B("Faint"), FontSize = 11.5, Margin = new Thickness(0, 10, 0, 0),
            Text = "Passwords, keys, stored usernames and secret fields are never shared. Credential entries aren't listed at all.",
        });

        // Activity
        var clear = new Button { Content = "Clear", Classes = { "flat" }, Foreground = Ui.B("Link"), FontSize = 11, Padding = new Thickness(4, 0), Command = _vm.ClearActivityCommand };
        DockPanel.SetDock(clear, Dock.Right);
        var actHead = Section("RECENT ACTIVITY");
        actHead.Margin = new Thickness(0);
        actHead.VerticalAlignment = VerticalAlignment.Center;
        body.Children.Add(new DockPanel { Margin = new Thickness(0, 16, 0, 6), Children = { clear, actHead } });
        var empty = new TextBlock { Text = "Nothing yet. Every tool call an AI app makes shows up here.", Foreground = Ui.B("Faint"), FontSize = 11.5, Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
        var list = new ItemsControl { ItemsSource = _vm.Activity, ItemTemplate = new FuncDataTemplate<McpActivity>((a, _) => a is null ? null : ActivityRow(a), false) };
        void Shown() { var any = _vm.Activity.Count > 0; empty.IsVisible = !any; clear.IsVisible = any; }
        _vm.Activity.CollectionChanged += (_, _) => Shown();
        Shown();
        body.Children.Add(new Border
        {
            Background = Ui.B("Bg"), BorderBrush = Ui.B("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Child = new Panel { Children = { empty, new ScrollViewer { MaxHeight = 190, Content = list } } },
        });

        return new Border
        {
            BorderThickness = new Thickness(1), BorderBrush = Ui.B("Border"),
            Child = new DockPanel { Children = { header, new ScrollViewer { Content = body } } },
        };
    }

    private static Button AppButton(string title, string sub, System.Windows.Input.ICommand cmd, string? tip = null, bool accent = false)
    {
        var b = new Button
        {
            Height = 42, Padding = new Thickness(9, 0), Margin = new Thickness(0, 0, 6, 6), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, Command = cmd,
            Content = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = Ui.B("TextStrong") }, new TextBlock { Text = sub, FontSize = 11, Foreground = Ui.B("Muted") } } },
        };
        if (accent) b.BorderBrush = Ui.B("Accent");
        if (tip is not null) ToolTip.SetTip(b, tip);
        return b;
    }

    private static Control ActivityRow(McpActivity a)
    {
        var what = new StackPanel { Children = { new TextBlock { Text = a.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11.5 } } };
        if (a.Detail is not null)
            what.Children.Add(new TextBlock { Text = a.Detail, Foreground = Ui.B("Bad"), FontSize = 10.5, TextWrapping = TextWrapping.Wrap, MaxHeight = 42, TextTrimming = TextTrimming.CharacterEllipsis });
        var g = Ui.Cols("56,94,*,14",
            (0, new TextBlock { Text = a.Time, FontFamily = Ui.Mono, FontSize = 11, Foreground = Ui.B("Faint") }),
            (1, new TextBlock { Text = a.Client, Foreground = Ui.B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11.5 }),
            (2, what),
            (3, new TextBlock { Text = a.Ok ? "✓" : "✕", Foreground = Ui.B(a.Ok ? "Ok" : "Bad"), HorizontalAlignment = HorizontalAlignment.Right }));
        return new Border { BorderBrush = Ui.B("BorderSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 5), Child = g };
    }

    /// <summary>Shows the box just under <paramref name="anchor"/> (the AI button), right-aligned to it.</summary>
    public void ShowUnder(Control anchor, Window owner)
    {
        _anchor = anchor;
        if (!IsVisible) Show(owner);
        Reposition();
        Activate();
    }

    public void Reposition()
    {
        if (_anchor is null) return;
        var br = _anchor.PointToScreen(new Point(_anchor.Bounds.Width, _anchor.Bounds.Height));
        var scale = RenderScaling;
        var w = (int)Math.Round(Bounds.Width * scale);
        Position = new PixelPoint(br.X - w, br.Y + (int)Math.Round(4 * scale));
    }

    public void HideBox()
    {
        Hide();
        (Owner as Window)?.Activate();
    }
}
