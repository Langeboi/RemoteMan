using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using RemoteMan.App.ViewModels;
using RemoteMan.App.Views;
using RemoteMan.Core.Model;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views;

/// <summary>The New entry menu, as on Windows: every entry type with a line of explanation, grouped, then templates.</summary>
public static class NewEntryMenu
{
    public static readonly IReadOnlyList<(string Group, EntryKind Kind, string Name, string Description, string Tag, string Color)> EntryTypes =
    [
        ("Remote desktop", EntryKind.Rdp, "RDP", "Windows desktops and servers", "RDP", "#5B9BEA"),
        ("Remote desktop", EntryKind.Vnc, "VNC", "Linux desktops, appliances", "VNC", "#5B9BEA"),
        ("Remote desktop", EntryKind.Proxmox, "Proxmox console", "A VM or container console", "PVE", "#5B9BEA"),
        ("Terminal", EntryKind.Ssh, "SSH", "Linux, switches, firewalls", "SSH", "accent"),
        ("Terminal", EntryKind.Telnet, "Telnet", "Older switches and devices", "TEL", "accent"),
        ("Terminal", EntryKind.Serial, "Serial console", "Serial port / USB console cable", "SER", "accent"),
        ("Files", EntryKind.Sftp, "SFTP / SCP", "Browse and copy files over SSH", "SFTP", "#D6A85E"),
        ("Files", EntryKind.Ftp, "FTP / FTPS", "Old-style file servers", "FTP", "#D6A85E"),
        ("Web", EntryKind.Web, "Web page", "Admin pages, dashboards", "WEB", "#8C9BF0"),
        ("Tools", EntryKind.PowerShell, "PowerShell remoting", "Enter-PSSession to a server", "PS", "#C77DDB"),
        ("Tools", EntryKind.WinBox, "WinBox", "MikroTik routers", "WBX", "#C77DDB"),
        ("Organize", EntryKind.Folder, "Folder", "Group entries, share a login", "DIR", "#9AA3AD"),
        ("Organize", EntryKind.Credential, "Credential", "Login to reuse across entries", "KEY", "#D6C25E"),
    ];

    private static MenuItem Heading(string text, bool first) => new()
    {
        Header = new TextBlock { Text = text.ToUpperInvariant(), FontSize = 10, Foreground = AvaloniaThemes.GetBrush("Faint") },
        IsEnabled = false, Margin = new Thickness(0, first ? 0 : 2, 0, 0), Padding = new Thickness(11, 2), MinHeight = 0,
    };

    private static Separator Rule() => new() { Margin = new Thickness(8, 2) };

    private static Control TwoLines(string name, string description)
    {
        var text = new StackPanel { Margin = new Thickness(2, 0) };
        text.Children.Add(new TextBlock { Text = name });
        text.Children.Add(new TextBlock { Text = description, FontSize = 11, Foreground = AvaloniaThemes.GetBrush("Muted") });
        return text;
    }

    /// <summary>Fills <paramref name="items"/> (a flyout's or a submenu's items) with the New entry choices.</summary>
    public static void Fill(ItemCollection items, MainViewModel vm, Func<Guid?> parent)
    {
        items.Clear();
        string? group = null;
        foreach (var t in EntryTypes)
        {
            if (t.Group != group)
            {
                if (group is not null) items.Add(Rule());
                items.Add(Heading(t.Group, group is null));
                group = t.Group;
            }
            var color = t.Color == "accent" ? AvaloniaThemes.GetColor("Accent") : Color.Parse(t.Color);
            var icon = new Avalonia.Controls.Shapes.Path
            {
                Width = 16, Height = 16, Stretch = Stretch.None, StrokeThickness = 1.3, Stroke = new ImmutableSolidColorBrush(color),
                StrokeJoin = PenLineJoin.Round, StrokeLineCap = PenLineCap.Round, Data = AvaloniaIcons.KindGeometry(t.Tag),
            };
            var kind = t.Kind.ToString();
            var mi = new MenuItem { Header = TwoLines(t.Name, t.Description), Icon = icon, MinWidth = 260, Padding = new Thickness(11, 3) };
            mi.Click += (_, _) => Later(() => _ = vm.NewEntryInAsync(kind, parent()));
            items.Add(mi);
        }

        items.Add(Rule());
        items.Add(Heading("From template", false));
        foreach (var t in vm.Templates)
        {
            var template = t;
            var proto = EntryTemplates.Prototype(t);
            var tag = EntryNode.KindTagFor(proto.Kind);
            var icon = new Image { Width = 16, Height = 16, Source = AvaloniaIcons.Render(proto.Icon, proto.IconColor, tag) };
            var mi = new MenuItem
            {
                Header = TwoLines(t.Name, t.Template?.Summary is { Length: > 0 } sum ? sum : IconCatalog.KindName(tag)),
                Icon = icon, MinWidth = 260, Padding = new Thickness(11, 3),
            };
            mi.Click += (_, _) => Later(() => _ = vm.NewFromTemplateAsync(template, parent()));
            items.Add(mi);
        }
        var manage = new MenuItem { Header = vm.Templates.Count == 0 ? "Make a template…" : "Templates…" };
        manage.Click += (_, _) => Later(() => vm.TemplatesDialog?.Invoke());
        items.Add(manage);
    }

    /// <summary>After the menu has closed: the dialogs these open wait in a nested frame.</summary>
    private static void Later(Action a) => Dispatcher.UIThread.Post(a, DispatcherPriority.Background);
}
