using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Sharing;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Sharing;

/// <summary>
/// The amber bar above a shared session (host and guests): who's in it, who has control, and the buttons that fit.
/// Shows itself only while the tab's <see cref="SessionViewModel.Share"/> is set.
/// </summary>
public sealed class ShareBar : Border
{
    private static readonly IBrush BarBg = new SolidColorBrush(Color.Parse("#1C1A14"));
    private static readonly IBrush BarLine = new SolidColorBrush(Color.Parse("#4A3D22"));
    private static readonly IBrush ChipCtl = new SolidColorBrush(Color.Parse("#2A2416"));
    private static IBrush B(string key) => AvaloniaThemes.GetBrush(key);

    private readonly SessionViewModel _session;
    private ShareBarViewModel? _bar;
    private readonly TextBlock _live = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _people = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
    private readonly Border _request = new() { Margin = new Thickness(12, 0, 0, 0), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(8, 1, 2, 1) };
    private readonly TextBlock _hint = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };

    public ShareBar(SessionViewModel session)
    {
        _session = session;
        Background = BarBg;
        BorderBrush = BarLine;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(10, 5);
        _live.Foreground = B("Warn");
        _hint.Foreground = B("Muted");
        _request.BorderBrush = B("Warn");
        _request.Background = ChipCtl;

        var dock = new DockPanel { LastChildFill = false };
        var live = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
            Children = { new Ellipse { Width = 8, Height = 8, Fill = B("Warn"), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center }, _live },
        };
        DockPanel.SetDock(live, Dock.Left);
        DockPanel.SetDock(_people, Dock.Left);
        DockPanel.SetDock(_actions, Dock.Right);
        DockPanel.SetDock(_request, Dock.Right);
        DockPanel.SetDock(_hint, Dock.Right);
        dock.Children.Add(live);
        dock.Children.Add(_people);
        dock.Children.Add(_actions);
        dock.Children.Add(_request);
        dock.Children.Add(_hint);
        Child = dock;

        session.PropertyChanged += OnSessionChanged;
        Attach(session.Share);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionViewModel.Share)) Dispatcher.UIThread.Post(() => Attach(_session.Share));
    }

    private void Attach(ShareBarViewModel? bar)
    {
        if (_bar is not null)
        {
            _bar.PropertyChanged -= OnBarChanged;
            _bar.People.CollectionChanged -= OnPeopleChanged;
        }
        _bar = bar;
        IsVisible = bar is not null;
        if (bar is null) return;
        bar.PropertyChanged += OnBarChanged;
        bar.People.CollectionChanged += OnPeopleChanged;
        Render();
    }

    private void OnBarChanged(object? sender, PropertyChangedEventArgs e) => Dispatcher.UIThread.Post(Render);
    private void OnPeopleChanged(object? sender, NotifyCollectionChangedEventArgs e) => Dispatcher.UIThread.Post(Render);

    private void Render()
    {
        if (_bar is not { } bar) return;
        _live.Text = bar.LiveText;
        _hint.Text = bar.Hint;

        _people.Children.Clear();
        foreach (var p in bar.People)
        {
            var role = new TextBlock { Text = p.Role, Foreground = p.HasControl ? B("Warn") : B("Faint"), FontSize = 11, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var chip = new Button
            {
                Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(2, 1, 9, 1), MinHeight = 22, CornerRadius = new CornerRadius(11),
                BorderBrush = p.HasControl ? B("Warn") : B("ButtonBorder"), Background = p.HasControl ? ChipCtl : B("Panel"),
                Cursor = new Cursor(p.CanGive ? StandardCursorType.Hand : StandardCursorType.Arrow),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new Border
                        {
                            Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Chat.ChatPanel.Hex(p.Color), Margin = new Thickness(0, 0, 6, 0),
                            Child = new TextBlock { Text = p.Initials, FontSize = 8, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#0F1113")), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                        },
                        new TextBlock { Text = p.Name, Foreground = B("Text"), VerticalAlignment = VerticalAlignment.Center },
                        role,
                    },
                },
            };
            ToolTip.SetTip(chip, p.ToolTip);
            var person = p;
            chip.Click += (_, _) => bar.GiveCommand.Execute(person);
            _people.Children.Add(chip);
        }

        _request.IsVisible = bar.Request is not null;
        if (bar.Request is { } r)
        {
            var give = new Button { Content = "Give", Classes = { "accent" }, MinHeight = 20, Padding = new Thickness(8, 0), Margin = new Thickness(8, 0, 0, 0) };
            give.Click += (_, _) => bar.GiveRequestedCommand.Execute(null);
            var notNow = new Button { Content = "Not now", Classes = { "flat" }, MinHeight = 20, Padding = new Thickness(8, 0), Margin = new Thickness(2, 0, 0, 0) };
            notNow.Click += (_, _) => bar.DismissRequestCommand.Execute(null);
            _request.Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { new TextBlock { Text = $"{r.Name} asks for control", Foreground = B("TextStrong"), VerticalAlignment = VerticalAlignment.Center }, give, notNow },
            };
        }

        _actions.Children.Clear();
        Button Act(string text, Action run, string? cls = null, IBrush? fg = null, string? tip = null)
        {
            var b = new Button { Content = text, MinHeight = 22, Padding = new Thickness(10, 0) };
            if (cls is not null) b.Classes.Add(cls);
            if (fg is not null) b.Foreground = fg;
            if (tip is not null) ToolTip.SetTip(b, tip);
            b.Click += (_, _) => run();
            _actions.Children.Add(b);
            return b;
        }
        if (bar.CanTakeBack) Act("Take back control", () => bar.TakeBackCommand.Execute(null), fg: B("Warn"));
        if (bar.CanGiveBack) Act("Give control back", () => bar.GiveBackCommand.Execute(null));
        if (bar.CanAsk) Act("Ask for control", () => bar.AskCommand.Execute(null), "accent");
        if (bar.IsHost) Act("Invite…", () => bar.InviteCommand.Execute(null), tip: "Invite more teammates");
        Act(bar.EndText, () => bar.EndCommand.Execute(null), fg: B("Bad"));
    }
}

/// <summary>A tab's view with the share bar above it (SSH, RDP and shared tabs).</summary>
public sealed class SharedFrame : DockPanel
{
    public SharedFrame(SessionViewModel session, Control view)
    {
        var bar = new ShareBar(session);
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(view);
    }
}

/// <summary>"Share this session": who to invite, who starts with control, and a couple of options.</summary>
public sealed class ShareInviteWindow : Window
{
    private readonly List<CheckBox> _people = new();
    private readonly TextBox _others = new() { Margin = new Thickness(0, 4, 0, 0), PlaceholderText = "login1, login2" };
    private readonly ComboBox _control = new() { Margin = new Thickness(0, 4, 0, 12), MinWidth = 200 };
    private readonly CheckBox _ask = new() { Content = "Teammates can ask for control", IsChecked = true, Margin = new Thickness(0, 3), MinWidth = 0 };
    private readonly CheckBox _chat = new() { Content = "Also post the invite in team chat", IsChecked = true, Margin = new Thickness(0, 3), MinWidth = 0 };
    private readonly Button _ok = new() { Content = "Invite", IsDefault = true, IsEnabled = false, MinWidth = 80, Classes = { "accent" } };

    public ShareInviteWindow(IReadOnlyList<string> online, string entryName, bool chatAvailable)
    {
        Title = $"Share {entryName}";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var muted = AvaloniaThemes.GetBrush("Muted");
        TextBlock Muted(string text, double top = 0) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0), FontSize = 11, Foreground = muted };
        TextBlock Heading(string text, double top = 0) => new() { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, top, 0, 0) };

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(Heading("Invite"));
        var list = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var u in online)
        {
            var c = new CheckBox { Content = $"{Short(u)}   ● online", Tag = u, Margin = new Thickness(0, 3), MinWidth = 0 };
            ToolTip.SetTip(c, u);
            c.IsCheckedChanged += (_, _) => Validate();
            _people.Add(c);
            list.Children.Add(c);
        }
        if (online.Count == 0) list.Children.Add(Muted("Nobody else is online right now. Type their login below; they get the invite in RemoteMan (and chat) for 10 minutes."));
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 240 });
        root.Children.Add(Muted("Others (database logins, comma separated)", 10));
        root.Children.Add(_others);
        _others.TextChanged += (_, _) => Validate();
        root.Children.Add(Heading("Starts with control", 14));
        root.Children.Add(_control);
        root.Children.Add(_ask);
        if (chatAvailable) root.Children.Add(_chat); else _chat.IsChecked = false;
        root.Children.Add(Muted("They see only this session, never the stored password, and don't need their own route to the server.", 8));

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        cancel.Click += (_, _) => Close(null);
        _ok.Click += (_, _) => { Tag = Choice; Close(Choice); };
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { _ok, cancel } });
        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(null); };

        if (_people.Count == 1) _people[0].IsChecked = true;
        Validate();
        Opened += (_, _) => { if (_people.Count == 0) _others.Focus(); };
    }

    public ShareInviteChoice Choice => new(Users, _control.SelectedItem is ComboBoxItem { Tag: string u } ? u : null, _ask.IsChecked == true, _chat.IsChecked == true);

    private IReadOnlyList<string> Users =>
        _people.Where(c => c.IsChecked == true).Select(c => (string)c.Tag!)
            .Concat((_others.Text ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private void Validate()
    {
        var users = Users;
        _ok.IsEnabled = users.Count > 0;
        _ok.Content = users.Count > 1 ? $"Invite {users.Count}" : "Invite";
        var keep = _control.SelectedItem is ComboBoxItem { Tag: string k } ? k : null;
        _control.Items.Clear();
        _control.Items.Add(new ComboBoxItem { Content = "You" });
        foreach (var u in users) _control.Items.Add(new ComboBoxItem { Content = Short(u), Tag = u });
        _control.SelectedItem = _control.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is string t && t == keep) ?? _control.Items[0];
    }

    private static string Short(string user) => user.Contains('\\') ? user[(user.LastIndexOf('\\') + 1)..] : user;
}

/// <summary>
/// A teammate's shared terminal: their output, written to the same xterm.js page at their size; keystrokes go back
/// only while you have control. Sharing an RDP screen needs Windows Desktop Sharing, so that shows a note here.
/// </summary>
public sealed class SharedSessionView : Panel
{
    private readonly SharedSessionViewModel _vm;
    private readonly NativeWebView _web = new() { IsVisible = false };
    private readonly StackPanel _waiting = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420 };
    private readonly TextBlock _waitTitle = new() { FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _waitText = new() { Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly StringBuilder _pending = new();
    private readonly DispatcherTimer _flush;
    private bool _ready, _hadControl, _closed;

    public SharedSessionView(SharedSessionViewModel vm)
    {
        _vm = vm;
        Background = AvaloniaThemes.GetBrush("Work");
        _waitTitle.Foreground = AvaloniaThemes.GetBrush("TextStrong");
        _waitText.Foreground = AvaloniaThemes.GetBrush("Faint");
        _waiting.Children.Add(_waitTitle);
        _waiting.Children.Add(_waitText);
        Children.Add(_web);
        Children.Add(_waiting);
        _flush = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Render, (_, _) => Flush());

        var c = vm.Client;
        c.StateChanged += s => Dispatcher.UIThread.Post(() => Apply(s));
        vm.Disposed += (_, _) => Close();
        vm.FocusRequested += () =>
        {
            if (vm.IsRdp || !_ready || !vm.TakeFocus()) return;
            _web.Focus();
            Post(new { t = "focus" });
        };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && IsVisible && _ready) Post(new { t = "focus" }); };

        if (vm.IsRdp)
        {
            _waitTitle.Text = $"{c.State.Host?.Name ?? vm.Invite.HostUser} is sharing an RDP screen";
            _waitText.Text = "Watching a shared RDP screen uses Windows Desktop Sharing, which Linux doesn't have. Shared terminals work. Ask them to share an SSH tab, or open the entry yourself.";
        }
        else StartTerminal(c);
        Apply(c.State);
    }

    private void StartTerminal(ShareClient c)
    {
        _waitTitle.Text = $"Joining {c.Welcome.EntryName}…";
        _web.WebMessageReceived += async (_, e) =>
        {
            try { await HandleAsync(c, e.Body); }
            catch (Exception) when (_closed) { }
            catch (Exception ex) { CrashLog.Write(ex, "shared terminal message"); }
        };
        c.Output += s => { lock (_pending) _pending.Append(s); Dispatcher.UIThread.Post(() => { if (_ready) _flush.Start(); }); };
        c.SizeChanged += (cols, rows) => Dispatcher.UIThread.Post(() => Post(new { t = "fixed", cols, rows }));
        var page = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "terminal", "terminal.html");
        _web.Navigate(new Uri(new Uri(page).AbsoluteUri + "?host=av"));
    }

    private async Task HandleAsync(ShareClient c, string? body)
    {
        if (string.IsNullOrEmpty(body)) return;
        using var doc = JsonDocument.Parse(body);
        var m = doc.RootElement;
        switch (m.GetProperty("t").GetString())
        {
            case "ready":
                _ready = true;
                Post(new { t = "fixed", cols = c.Cols, rows = c.Rows });
                Post(new { t = "stdin", on = c.HasControl });
                if (c.Welcome.History.Length > 0) Post(new { t = "out", d = c.Welcome.History });
                _waiting.IsVisible = false;
                _web.IsVisible = true;
                lock (_pending) if (_pending.Length > 0) _flush.Start();
                if (_vm.TakeFocus()) { _web.Focus(); Post(new { t = "focus" }); }
                break;
            case "data":
                c.SendInput(m.GetProperty("d").GetString() ?? "");
                break;
            case "copy":
                if (m.GetProperty("d").GetString() is { Length: > 0 } text && TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
                break;
            case "paste":
                if (c.HasControl && TopLevel.GetTopLevel(this)?.Clipboard is { } clip && await clip.TryGetTextAsync() is { Length: > 0 } paste)
                    c.SendInput(paste.Replace("\r\n", "\r").Replace('\n', '\r'));
                break;
        }
    }

    private void Flush()
    {
        _flush.Stop();
        string chunk;
        lock (_pending)
        {
            if (_pending.Length == 0) return;
            chunk = _pending.ToString();
            _pending.Clear();
        }
        Post(new { t = "out", d = chunk });
    }

    private void Post(object message)
    {
        if (_closed || !_ready) return;
        try { _ = _web.InvokeScript("window.__rmHost(" + JsonSerializer.Serialize(message) + ")"); }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
    }

    private void Apply(ShareSnapshot s)
    {
        if (_closed) return;
        var mine = s.ControllerId == _vm.Client.MyId;
        if (!_vm.IsRdp && _ready)
        {
            Post(new { t = "stdin", on = mine });
            if (mine && !_hadControl) Post(new { t = "focus" });
        }
        _hadControl = mine;
        _vm.StatusText = $"Shared by {s.Host?.Name} · {_vm.Client.Via} · {(mine ? "you have control" : $"{s.Controller?.Name} has control")}";
    }

    private void Close()
    {
        _closed = true;
        _flush.Stop();
    }
}
