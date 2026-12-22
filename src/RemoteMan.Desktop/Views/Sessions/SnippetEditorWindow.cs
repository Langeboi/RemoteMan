using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.Core.Model;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>Edits a snippet in place; the caller saves it (or deletes it when <see cref="DeleteRequested"/>).</summary>
public sealed class SnippetEditorWindow : Window
{
    private readonly Entry _e;
    private readonly TextBox _name = new() { Margin = new Thickness(0, 2) };
    private readonly AutoCompleteBox _group = new() { Margin = new Thickness(0, 2), FilterMode = AutoCompleteFilterMode.ContainsOrdinal, MinimumPrefixLength = 0 };
    private readonly TextBox _command = new()
    {
        Margin = new Thickness(0, 2), AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap,
        VerticalContentAlignment = VerticalAlignment.Top, FontFamily = new FontFamily("Cascadia Mono, DejaVu Sans Mono, Liberation Mono, monospace"),
    };
    private readonly CheckBox _enter = new() { Content = "Run it right away (press Enter after the text)" };

    public bool DeleteRequested { get; private set; }

    public SnippetEditorWindow(Entry snippet, IEnumerable<string> groups)
    {
        _e = snippet;
        var s = snippet.Snippet ??= new SnippetData();
        Title = "Snippet";
        Width = 520; Height = 400; MinWidth = 420; MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var muted = AvaloniaThemes.GetBrush("Muted");
        TextBlock L(string t, bool top = false) => new()
        {
            Text = t, Foreground = muted, VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Center, Margin = new Thickness(0, top ? 6 : 0, 0, 0),
        };
        ToolTip.SetTip(_group, "Category/Group, e.g. Debian/Network or Lab 3/Routers. Without a slash, it is a category of its own.");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("80,*"), RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"), Margin = new Thickness(12, 10) };
        void Add(Control c, int row, int col) { Grid.SetRow(c, row); Grid.SetColumn(c, col); grid.Children.Add(c); }
        Add(L("Name"), 0, 0); Add(_name, 0, 1);
        Add(L("Group"), 1, 0); Add(_group, 1, 1);
        Add(L("Command", true), 2, 0); Add(_command, 2, 1);
        Add(_enter, 3, 1);
        Add(new TextBlock
        {
            Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
            Text = "Off by default: the text is typed and you press Enter. End it with a space if a value goes after it. Group as Category/Group, e.g. Debian/Network. In several lines, all but the last run as they are typed. {host}, {user} and {name} are replaced with each session's host, login and entry name.",
        }, 4, 1);

        var delete = new Button { Content = "Delete", MinWidth = 76, IsVisible = snippet.Revision != 0 };
        var ok = new Button { Content = "OK", MinWidth = 76, IsDefault = true };
        ok.Classes.Add("accent");
        var cancel = new Button { Content = "Cancel", MinWidth = 76, IsCancel = true };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(ok); right.Children.Add(cancel);
        var foot = new DockPanel { Margin = new Thickness(10, 8) };
        DockPanel.SetDock(delete, Dock.Left);
        foot.Children.Add(delete); foot.Children.Add(right);
        var footBorder = new Border { Child = foot, BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(0, 1, 0, 0), Background = AvaloniaThemes.GetBrush("Header") };
        var heading = new Border
        {
            Height = 28, Background = AvaloniaThemes.GetBrush("Header"), BorderBrush = AvaloniaThemes.GetBrush("Border"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new TextBlock { Text = snippet.Revision == 0 ? "New snippet" : $"Edit snippet: {snippet.Name}", Margin = new Thickness(10, 0), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
        };
        var root = new DockPanel();
        DockPanel.SetDock(heading, Dock.Top); DockPanel.SetDock(footBorder, Dock.Bottom);
        root.Children.Add(heading); root.Children.Add(footBorder); root.Children.Add(grid);
        Content = root;

        _name.Text = snippet.Name;
        _group.ItemsSource = groups.ToList();
        _group.Text = s.Group ?? "";
        _command.Text = s.Command;
        _enter.IsChecked = s.PressEnter;
        ok.Click += (_, _) => OnOk();
        cancel.Click += (_, _) => Close(false);
        delete.Click += (_, _) =>
        {
            if (!Dialogs.Confirm($"Delete snippet \"{_e.Name}\"?", "", "Delete", this)) return;
            DeleteRequested = true;
            Close(true);
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
        Opened += (_, _) => (snippet.Name.Length == 0 ? _name : _command).Focus();
    }

    private void OnOk()
    {
        var command = (_command.Text ?? "").Replace("\r\n", "\n").TrimEnd('\n');
        if (command.Trim().Length == 0) { _command.Focus(); return; }
        var name = (_name.Text ?? "").Trim();
        if (name.Length == 0) name = command.Split('\n')[0].Trim() is { Length: > 40 } l ? l[..40] : command.Split('\n')[0].Trim();
        _e.Name = name;
        _e.Snippet!.Command = command;
        _e.Snippet.Group = string.IsNullOrWhiteSpace(_group.Text) ? null : _group.Text.Trim();
        _e.Snippet.PressEnter = _enter.IsChecked == true;
        Close(true);
    }
}
