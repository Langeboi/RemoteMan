using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.ViewModels;
using RemoteMan.Desktop.Platform;
using Path = Avalonia.Controls.Shapes.Path;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>The What's new tab: what this update brought, then earlier changes, and a link to all releases.</summary>
public sealed class WhatsNewView : Border
{
    private static IBrush B(string key) => AvaloniaThemes.GetBrush(key);

    public WhatsNewView(WhatsNewViewModel vm)
    {
        Background = B("Bg");
        BorderBrush = B("Border");
        BorderThickness = new Thickness(1, 0, 1, 1);
        var root = new StackPanel { Margin = new Thickness(28, 22, 28, 20), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };

        var icon = new Path { Classes = { "icon" }, Data = AvaloniaIcons.KindGeometry(WhatsNewViewModel.NewsTag), Width = 24, Height = 24, Stretch = Stretch.Uniform, Margin = new Thickness(0, 4, 12, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(icon, Dock.Left);
        var sub = new TextBlock { FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, Foreground = B("Muted"), Text = $"{vm.Heading} · {vm.Subtitle}" };
        root.Children.Add(new DockPanel
        {
            Margin = new Thickness(0, 0, 0, 18),
            Children = { icon, new StackPanel { Children = { new TextBlock { Text = "What's new", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong") }, sub } } },
        });

        if (vm.HasFresh)
        {
            root.Children.Add(Section("NEW IN THIS UPDATE"));
            var list = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            foreach (var r in vm.Fresh) list.Children.Add(Card(r));
            root.Children.Add(list);
        }
        if (vm.HasEarlier)
        {
            root.Children.Add(Section(vm.EarlierTitle.ToUpperInvariant()));
            var list = new StackPanel { Opacity = 0.85 };
            foreach (var r in vm.Earlier) list.Children.Add(Card(r));
            root.Children.Add(list);
        }
        var all = new Button { Classes = { "flat" }, Content = "All releases on GitHub", Foreground = B("Link"), Padding = new Thickness(2, 0), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        all.Click += (_, _) => vm.OpenReleasesCommand.Execute(null);
        root.Children.Add(all);

        var scroll = new ScrollViewer { Content = root, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        SmoothScroll.SetIsEnabled(scroll, true);
        Child = scroll;
    }

    private static TextBlock Section(string text) => new()
    {
        Text = text, Foreground = B("Muted"), FontSize = 10.5, FontWeight = FontWeight.SemiBold, LetterSpacing = 0.6, Margin = new Thickness(2, 0, 0, 8),
    };

    private static Control Card(WhatsNewRow r)
    {
        var title = new TextBlock { Text = r.Title, Foreground = B("TextStrong"), FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var head = new DockPanel();
        if (r.IsNew)
        {
            var badge = new Border
            {
                Background = B("AccentDim"), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 1), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = "New", Foreground = B("Accent"), FontSize = 10.5, FontWeight = FontWeight.SemiBold },
            };
            DockPanel.SetDock(badge, Dock.Right);
            head.Children.Add(badge);
        }
        head.Children.Add(title);
        var body = new StackPanel { Children = { head } };
        if (r.HasNotes)
        {
            var notes = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var n in r.Notes)
            {
                var dot = new Ellipse { Width = 4, Height = 4, Fill = B("Faint"), Margin = new Thickness(2, 7, 9, 0), VerticalAlignment = VerticalAlignment.Top };
                DockPanel.SetDock(dot, Dock.Left);
                notes.Children.Add(new DockPanel { Margin = new Thickness(0, 2, 0, 0), Children = { dot, new TextBlock { Text = n, Foreground = B("Text"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap } } });
            }
            body.Children.Add(notes);
        }
        if (r.Meta.Length > 0) body.Children.Add(new TextBlock { Text = r.Meta, Foreground = B("Faint"), FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
        return new Border
        {
            Background = B("Depth.Card"), BorderBrush = B("Depth.CardBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(14, 10), Margin = new Thickness(0, 0, 0, 8), Child = body,
        };
    }
}
