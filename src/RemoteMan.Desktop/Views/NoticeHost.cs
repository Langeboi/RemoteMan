using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteMan.App.ViewModels;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views;

/// <summary>
/// The cards in the bottom-right corner: chat messages for you while chat is closed, connection problems, and
/// shared-session invites with Join. A popup, so it shows above terminals and web pages too; only while the
/// window is active, because a popup floats above other apps.
/// </summary>
public sealed class NoticeHost
{
    private static IBrush B(string key) => AvaloniaThemes.GetBrush(key);

    private readonly Window _window;
    private readonly MainViewModel _vm;
    private readonly Popup _popup = new()
    {
        Placement = PlacementMode.TopEdgeAlignedRight, IsLightDismissEnabled = false, Focusable = false, HorizontalOffset = -12, VerticalOffset = -8,
    };
    private readonly StackPanel _stack = new() { Width = 340, Spacing = 8, Background = Brushes.Transparent };

    public NoticeHost(Window window, Control anchor, Panel host, MainViewModel vm)
    {
        _window = window;
        _vm = vm;
        _popup.PlacementTarget = anchor;
        _popup.Child = _stack;
        host.Children.Add(_popup);
        vm.Notices.CollectionChanged += OnChanged;
        vm.Chat.Toasts.CollectionChanged += OnChanged;
        window.Activated += (_, _) => Update();
        window.Deactivated += (_, _) => Update();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty || e.Property == Visual.BoundsProperty) Dispatcher.UIThread.Post(Reposition, DispatcherPriority.Background);
            if (e.Property == InputElement.IsKeyboardFocusWithinProperty || e.Property == Window.WindowStateProperty) Dispatcher.UIThread.Post(Update);
        };
        window.PositionChanged += (_, _) => Reposition();
    }

    private void OnChanged(object? sender, NotifyCollectionChangedEventArgs e) => Dispatcher.UIThread.Post(Rebuild);

    private void Rebuild()
    {
        _stack.Children.Clear();
        foreach (var t in _vm.Chat.Toasts.ToList()) _stack.Children.Add(Toast(t));
        foreach (var n in _vm.Notices.ToList()) _stack.Children.Add(Card(n));
        Update();
        Dispatcher.UIThread.Post(Reposition, DispatcherPriority.Background);
    }

    private void Update()
    {
        // Some X11 window managers never tell the app it's active; keyboard focus inside the window counts too.
        var active = _window.IsActive || _window.IsKeyboardFocusWithin;
        var show = _stack.Children.Count > 0 && active && _window.WindowState != WindowState.Minimized;
        if (_popup.IsOpen != show) _popup.IsOpen = show;
    }

    /// <summary>The popup stays where it opened; nudge it after the window moved or resized.</summary>
    private void Reposition()
    {
        if (!_popup.IsOpen) return;
        _popup.HorizontalOffset -= 0.1;
        _popup.HorizontalOffset += 0.1;
    }

    private Control Toast(ChatToast t)
    {
        var dismiss = new Button { Classes = { "flat" }, Content = "✕", FontSize = 10, Padding = new Thickness(4, 0), MinHeight = 18 };
        ToolTip.SetTip(dismiss, "Dismiss");
        dismiss.Click += (_, e) => { _vm.Chat.DismissToastCommand.Execute(t); e.Handled = true; };
        DockPanel.SetDock(dismiss, Dock.Right);
        var head = new DockPanel
        {
            Children =
            {
                dismiss,
                new TextBlock { Text = t.Sender, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong"), VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = t.Where, Foreground = B("Muted"), FontSize = 11, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var reply = new Button { Classes = { "flat" }, Content = "Reply", Foreground = B("Accent"), Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left };
        reply.Click += (_, e) => { _vm.Chat.OpenToastCommand.Execute(t); e.Handled = true; };
        var body = new StackPanel
        {
            Margin = new Thickness(10, 8, 8, 8),
            Children = { head, new TextBlock { Text = t.Text, TextWrapping = TextWrapping.Wrap, MaxHeight = 54, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 4), Foreground = B("Text") }, reply },
        };
        var bar = new Border { Width = 3, Background = B("Accent"), CornerRadius = new CornerRadius(3, 0, 0, 3) };
        DockPanel.SetDock(bar, Dock.Left);
        var avatar = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Chat.ChatPanel.Hex(t.Color), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 9, 0, 0),
            Child = new TextBlock { Text = t.Initials, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = B("Bg"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        DockPanel.SetDock(avatar, Dock.Left);
        var card = Shell(new DockPanel { Children = { bar, avatar, body } });
        card.Cursor = new Cursor(StandardCursorType.Hand);
        card.PointerReleased += (_, e) => { if (!e.Handled) _vm.Chat.OpenToastCommand.Execute(t); };
        return card;
    }

    private Control Card(Notice n)
    {
        var accent = n.IsWarning ? B("Warn") : B("Bad");
        var dismiss = new Button { Classes = { "flat" }, Content = "✕", FontSize = 10, Padding = new Thickness(4, 0), MinHeight = 18 };
        ToolTip.SetTip(dismiss, "Dismiss");
        dismiss.Click += (_, _) => _vm.DismissNoticeCommand.Execute(n);
        DockPanel.SetDock(dismiss, Dock.Right);
        var age = new TextBlock { Foreground = B("Muted"), FontSize = 11, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
        age.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(Notice.Age)) { Source = n });
        DockPanel.SetDock(age, Dock.Right);
        var icon = new Path { Classes = { "icon" }, Stroke = accent, Margin = new Thickness(0, 0, 7, 0), Data = AvaloniaIcons.KindGeometry(n.KindTag.Length > 0 ? n.KindTag : "DIR") };
        if (n.KindTag.Length == 0) icon.Data = Geometry.Parse("M8,2 A6,6 0 1 1 7.99,2 M8,5 V8.5 M8,11 V11.2");
        DockPanel.SetDock(icon, Dock.Left);
        var head = new DockPanel
        {
            Children = { dismiss, age, icon, new TextBlock { Text = n.Title, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center } },
        };
        var body = new StackPanel { Margin = new Thickness(10, 8, 8, 8), Children = { head } };
        body.Children.Add(new TextBlock { Text = n.Problem.Why, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(23, 4, 0, 2), Foreground = B("Text") });
        if (n.HasHint) body.Children.Add(new TextBlock { Text = n.Problem.Hint, TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = B("Muted"), Margin = new Thickness(23, 0, 0, 4) });
        var links = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(17, 2, 0, 0) };
        void Link(string text, Action run)
        {
            var b = new Button { Classes = { "flat" }, Content = text, Foreground = B("Accent"), Padding = new Thickness(6, 0) };
            b.Click += (_, _) => run();
            links.Children.Add(b);
        }
        if (n.CanRetry) Link("Retry", () => _vm.RetryNoticeCommand.Execute(n));
        if (n.CanEdit) Link("Edit entry", () => _vm.EditNoticeEntryCommand.Execute(n));
        if (n.HasDetails) Link("Details", () => _vm.NoticeDetailsCommand.Execute(n));
        if (links.Children.Count > 0) body.Children.Add(links);
        if (n.HasActions)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(21, 4, 0, 0) };
            foreach (var a in n.Actions)
            {
                var b = new Button { Content = a.Label, MinHeight = 22, Padding = new Thickness(10, 0) };
                if (a.Primary) b.Classes.Add("accent");
                b.Click += (_, _) => a.Command.Execute(null);
                actions.Children.Add(b);
            }
            body.Children.Add(actions);
        }
        var bar = new Border { Width = 3, Background = accent, CornerRadius = new CornerRadius(3, 0, 0, 3) };
        DockPanel.SetDock(bar, Dock.Left);
        var card = Shell(new DockPanel { Children = { bar, body } });
        card.Bind(Visual.OpacityProperty, new ReflectionBinding(nameof(Notice.IsFaded)) { Source = n, Converter = new FuncValueConverter<bool, double>(f => f ? 0.35 : 1) });
        card.PointerEntered += (_, _) => { n.IsHovered = true; n.IsFaded = false; };
        card.PointerExited += (_, _) => { n.IsHovered = false; n.Shown = DateTimeOffset.Now; };
        return card;
    }

    private static Border Shell(Control child) => new()
    {
        Background = B("Panel"), BorderBrush = B("ButtonBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
        BoxShadow = BoxShadows.Parse("0 3 14 0 #73000000"), Child = child,
    };
}
