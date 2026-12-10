using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.Services;
using RemoteMan.Core.Chat;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Chat;

/// <summary>Chat > New group: a name and the people in it. Returns true from ShowDialog when created.</summary>
public sealed class NewChatGroupWindow : Window
{
    private readonly TextBox _name = new() { Margin = new Thickness(0, 4, 0, 12) };
    private readonly List<CheckBox> _people = new();
    private readonly Button _ok = new() { Content = "Create group", IsDefault = true, IsEnabled = false, MinWidth = 90, Classes = { "accent" } };

    public string GroupName => (_name.Text ?? "").Trim();
    public IReadOnlyList<string> Members => _people.Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToList();

    public NewChatGroupWindow(IReadOnlyList<string> users)
    {
        Title = "New chat group";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Name" });
        root.Children.Add(_name);
        root.Children.Add(new TextBlock { Text = "People" });
        var list = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var u in users)
        {
            var c = new CheckBox { Content = u, Tag = u, Margin = new Thickness(0, 2), MinWidth = 0 };
            _people.Add(c);
            list.Children.Add(c);
        }
        if (users.Count == 0)
            list.Children.Add(new TextBlock
            {
                Text = "Nobody else has used chat on this database yet. You can still make the group and add people later by making a new one.",
                TextWrapping = TextWrapping.Wrap, Foreground = AvaloniaThemes.GetBrush("Muted"),
            });
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 280 });

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 76 };
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { _ok, cancel } });
        Content = root;

        _name.TextChanged += (_, _) => _ok.IsEnabled = GroupName.Length > 0;
        _ok.Click += (_, _) => { Tag = true; Close(true); };
        cancel.Click += (_, _) => Close(false);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
        Opened += (_, _) => _name.Focus();
    }
}

/// <summary>☰ > Chat GIFs (GIPHY): the API key and content rating everyone on the data source uses.</summary>
public sealed class GiphySettingsWindow : Window
{
    private readonly IntegrationSettings _shared;
    private readonly TextBox _key = new() { PasswordChar = '●', Margin = new Thickness(0, 4, 0, 4) };
    private readonly ComboBox _rating = new() { Width = 220, Margin = new Thickness(0, 4, 0, 12) };
    private readonly TextBlock _result = new() { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontSize = 11 };
    private readonly Button _save = new() { Content = "Save", MinWidth = 76, IsDefault = true, Classes = { "accent" } };
    private bool _remove;

    private static readonly (string Value, string Name)[] Ratings =
    [
        ("g", "G: suitable for everyone"),
        ("pg", "PG"),
        ("pg-13", "PG-13"),
        ("r", "R: no limit"),
    ];

    public GiphySettingsWindow(IntegrationSettings shared)
    {
        _shared = shared;
        Title = "Chat GIFs (GIPHY)";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var muted = AvaloniaThemes.GetBrush("Muted");

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 12), Foreground = muted,
            Text = (shared.WhyNotChangeable ?? shared.Note(shared.GiphyRow is null ? IntegrationOrigin.None : IntegrationOrigin.DataSource, shared.GiphyRow))
                   + (shared.GiphyProblem is { } p ? " " + p : ""),
        });
        root.Children.Add(new TextBlock { Text = "GIPHY API key", FontWeight = FontWeight.SemiBold });
        root.Children.Add(_key);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = muted, Margin = new Thickness(0, 0, 0, 4),
            Text = (shared.GiphyApiKey is not null ? "A key is saved. Leave this empty to keep it, or paste a new one. " : "")
                   + "Make a free one at developers.giphy.com (Create an app, choose API). It's saved in the data source, encrypted with its vault passphrase, "
                   + "and the GIF button shows in everyone's chat. Searches go from each computer to GIPHY; the GIF you pick is sent as a file, "
                   + "so the people reading it don't contact GIPHY." };
        root.Children.Add(hint);
        var open = new Button { Classes = { "flat" }, Content = "Open developers.giphy.com", Foreground = AvaloniaThemes.GetBrush("Link"), Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 12) };
        open.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("https://developers.giphy.com/dashboard/") { UseShellExecute = true }); } catch (Exception) { } };
        root.Children.Add(open);

        root.Children.Add(new TextBlock { Text = "Content rating", FontWeight = FontWeight.SemiBold });
        foreach (var (v, n) in Ratings) _rating.Items.Add(new ComboBoxItem { Content = n, Tag = v });
        _rating.SelectedIndex = Math.Max(0, Array.FindIndex(Ratings, r => r.Value == shared.GiphyRating));
        root.Children.Add(_rating);

        var testButton = new Button { Content = "Test key", MinWidth = 90 };
        testButton.Click += async (_, _) => await TestAsync();
        _result.Foreground = muted;
        root.Children.Add(new DockPanel { Children = { testButton, _result } });

        var buttons = new DockPanel { Margin = new Thickness(0, 18, 0, 0), LastChildFill = false };
        if (shared.GiphyApiKey is not null)
        {
            var remove = new Button { Content = "Remove key", IsEnabled = shared.CanChange };
            remove.Click += async (_, _) => { _remove = true; await SaveAsync(); };
            buttons.Children.Add(remove);
        }
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 76, Margin = new Thickness(6, 0, 0, 0) };
        cancel.Click += (_, _) => Close(false);
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(_save, Dock.Right);
        _save.IsEnabled = shared.CanChange;
        _save.Click += async (_, _) => await SaveAsync();
        buttons.Children.Add(cancel);
        buttons.Children.Add(_save);
        root.Children.Add(buttons);
        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
        Opened += (_, _) => _key.Focus();
    }

    private string Rating => (_rating.SelectedItem as ComboBoxItem)?.Tag as string ?? "g";
    private string Typed => (_key.Text ?? "").Trim();

    private async Task TestAsync()
    {
        var key = Typed.Length > 0 ? Typed : _shared.GiphyApiKey;
        if (string.IsNullOrEmpty(key)) { _result.Text = "Paste a key first"; return; }
        _result.Text = "Testing…";
        try
        {
            var gifs = await new GiphyClient(key, Rating).SearchAsync("hello");
            _result.Text = $"OK: GIPHY answered with {gifs.Count} GIFs";
        }
        catch (Exception ex) { _result.Text = ex.Message; }
    }

    private async Task SaveAsync()
    {
        _save.IsEnabled = false;
        try
        {
            await _shared.SaveGiphyAsync(_remove ? "" : Typed.Length > 0 ? Typed : null, Rating);
            Tag = true;
            Close(true);
        }
        catch (Exception ex)
        {
            _result.Text = $"Couldn't save: {ex.Message}";
            _save.IsEnabled = true;
            _remove = false;
        }
    }
}
