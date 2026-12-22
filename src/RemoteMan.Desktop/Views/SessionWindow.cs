using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.ViewModels;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views;

/// <summary>A session in its own window ("Open in: its own window" or full screen). F11 switches between the two;
/// closing the window ends the session.</summary>
public sealed class SessionWindow : Window
{
    private readonly DockPanel _bar;

    public SessionWindow(SessionViewModel vm, MainViewModel main, Window owner)
    {
        Title = $"{vm.Entry.Name} - RemoteMan";
        Icon = owner.Icon;
        var screen = owner.Screens.ScreenFromWindow(owner)?.WorkingArea;
        var scale = owner.RenderScaling;
        Width = Math.Min(1280, (screen?.Width ?? 1600) / scale * 0.8);
        Height = Math.Min(800, (screen?.Height ?? 1000) / scale * 0.8);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = AvaloniaThemes.GetBrush("Bg");

        // The same views as the tabs use, chosen by session type.
        SessionViews.Register(DataTemplates, main);

        var hint = new TextBlock { Text = "F11: window / full screen", FontSize = 11, Margin = new Thickness(10, 3), Classes = { "muted" } };
        var status = new TextBlock { FontSize = 11, Margin = new Thickness(10, 3), Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis };
        status.Bind(TextBlock.TextProperty, new Binding(nameof(SessionViewModel.StatusText)) { Source = vm });
        DockPanel.SetDock(hint, Dock.Right);
        _bar = new DockPanel { Background = AvaloniaThemes.GetBrush("Panel"), Children = { hint, status } };

        var root = new DockPanel();
        DockPanel.SetDock(_bar, Dock.Bottom);
        root.Children.Add(_bar);
        if (vm.TabBrush is IBrush brush)
        {
            var stripe = new Border { Height = 3, Background = brush };
            DockPanel.SetDock(stripe, Dock.Top);
            root.Children.Add(stripe);
        }
        root.Children.Add(new ContentControl { Content = vm, Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch });
        Content = root;

        vm.IsActive = true;
        vm.CloseRequested += (_, _) => Close();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.F11) return;
            SetFullScreen(WindowState != WindowState.FullScreen);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closed += (_, _) => { vm.IsActive = false; vm.Dispose(); };
        if (vm.FullScreen) Opened += (_, _) => SetFullScreen(true);
    }

    private void SetFullScreen(bool on)
    {
        WindowState = on ? WindowState.FullScreen : WindowState.Normal;
        _bar.IsVisible = !on;
    }
}
