using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.ViewModels;

namespace RemoteMan.Desktop.Views;

/// <summary>Which view shows which kind of tab.</summary>
public static class SessionViews
{
    public static void Register(DataTemplates templates, MainViewModel main)
    {
        // SSH, RDP and shared tabs get the amber share bar above them while they're shared.
        templates.Add(new FuncDataTemplate<SshSessionViewModel>((s, _) => new Sharing.SharedFrame(s, new Sessions.SshView(s, main)), supportsRecycling: false));
        templates.Add(new FuncDataTemplate<RdpSessionViewModel>((s, _) => new Sharing.SharedFrame(s, new Sessions.RdpView(s)), supportsRecycling: false));
        templates.Add(new FuncDataTemplate<SharedSessionViewModel>((s, _) => new Sharing.SharedFrame(s, new Sharing.SharedSessionView(s)), supportsRecycling: false));
        templates.Add(new FuncDataTemplate<WebSessionViewModel>((s, _) => new Sessions.WebView(s), supportsRecycling: false));
        templates.Add(new FuncDataTemplate<DashboardViewModel>((s, _) => new Sessions.DashboardView { DataContext = s }, supportsRecycling: false));
        templates.Add(new FuncDataTemplate<OverviewViewModel>((s, _) => new Sessions.OverviewView { DataContext = s }, supportsRecycling: false));
        templates.Add(new FuncDataTemplate<WhatsNewViewModel>((s, _) => new Sessions.WhatsNewView(s), supportsRecycling: false));
        templates.Add(new FuncDataTemplate<FilesSessionViewModel>((s, _) => new Sessions.FilesView(s), supportsRecycling: false));
        templates.Add(new FuncDataTemplate<ConfigBackupsSessionViewModel>((s, _) => new Sessions.ConfigBackupsView(s), supportsRecycling: false));
        templates.Add(new FuncDataTemplate<SessionViewModel>((s, _) => new ComingSoonView(s), supportsRecycling: false));
    }
}

/// <summary>A tab whose view hasn't come to this app yet: says so, and offers what does work.</summary>
public sealed class ComingSoonView : Border
{
    public ComingSoonView(SessionViewModel s)
    {
        Background = (IBrush?)Application.Current?.FindResource("Bg");
        BorderBrush = (IBrush?)Application.Current?.FindResource("Border");
        BorderThickness = new Thickness(1, 0, 1, 1);
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 6, MaxWidth = 460 };
        panel.Children.Add(new TextBlock { Text = s.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(new TextBlock
        {
            Text = "This kind of tab is coming to the Linux app in a later test build.",
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Classes = { "muted" },
        });
        Child = panel;
    }
}
