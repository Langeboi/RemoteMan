using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using RemoteMan.App.Views;
using RemoteMan.Core.Model;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Editor;

/// <summary>
/// Change icon for any entry: the normal icon, a line glyph or a vendor mark, and a colour, with a live preview of the tree row.
/// Returns false when cancelled; icon and color come back null for "the normal one".
/// </summary>
public static class EntryIconPicker
{
    public static bool Show(Window owner, Entry entry, out string? icon, out string? color)
    {
        var folder = entry.Kind == EntryKind.Folder;
        var tag = folder ? "DIR" : RemoteMan.App.ViewModels.EntryNode.KindTagFor(entry.Kind);
        var kindName = IconCatalog.KindName(tag);
        string? glyph = folder && entry.Icon == "folder" ? null : entry.Icon;
        string? hex = folder && string.Equals(entry.IconColor, IconCatalog.DefaultColor, StringComparison.OrdinalIgnoreCase) ? null : entry.IconColor;
        var accent = AvaloniaThemes.GetBrush("Accent");
        var soft = AvaloniaThemes.GetBrush("Border");
        var muted = AvaloniaThemes.GetBrush("Muted");
        var panelBg = AvaloniaThemes.GetBrush("Panel");

        var panel = new StackPanel { Width = 344 };
        var preview = new Image { Width = 16, Height = 16, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var row = new DockPanel { Height = 26, Margin = new Thickness(0, 0, 0, 12), Background = panelBg };
        row.Children.Add(preview);
        row.Children.Add(new TextBlock { Text = entry.Name, FontWeight = folder ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(row);

        TextBlock Label(string text) => new() { Text = text, Foreground = muted, FontSize = 11, Margin = new Thickness(0, 0, 0, 4) };

        panel.Children.Add(Label($"Glyph (the first one is the normal {kindName} icon)"));
        var glyphs = new UniformGrid { Columns = 8, Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(glyphs);
        var vendorStack = new StackPanel();
        panel.Children.Add(new ScrollViewer
        {
            Content = vendorStack, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 0, 10),
        });
        var colorLabel = Label("Colour");
        panel.Children.Add(colorLabel);
        var colors = new WrapPanel();
        panel.Children.Add(colors);

        var glyphButtons = new List<ToggleButton>();
        var colorButtons = new List<ToggleButton>();
        IBrush CurrentBrush() => hex is null ? AvaloniaIcons.DefaultBrush(tag) : AvaloniaIcons.FolderBrush(hex);
        bool IsVendor(string? k) => IconCatalog.FindMark(k) is not null;

        void Refresh()
        {
            preview.Source = AvaloniaIcons.RenderWith(glyph, CurrentBrush(), tag);
            foreach (var b in glyphButtons)
            {
                var key = (string?)b.Tag;
                var on = key == glyph;
                b.IsChecked = on;
                b.BorderBrush = on ? accent : soft;
                if (!IsVendor(key)) ((Image)b.Content!).Source = AvaloniaIcons.RenderWith(key, on ? CurrentBrush() : muted, tag);
            }
            var vendor = IsVendor(glyph);
            colors.Opacity = vendor ? 0.35 : 1;
            colorLabel.Text = vendor ? "Colour (vendor icons keep their own colours)" : "Colour";
            foreach (var b in colorButtons)
            {
                var on = string.Equals((string?)b.Tag, hex, StringComparison.OrdinalIgnoreCase);
                b.IsChecked = on;
                b.BorderBrush = on ? Brushes.White : Brushes.Transparent;
            }
        }

        void AddGlyph(Panel host, string? key, string name)
        {
            var b = new ToggleButton
            {
                Tag = key, Height = 34, Margin = new Thickness(0, 0, 5, 5), Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = new Image { Width = 16, Height = 16, Source = AvaloniaIcons.RenderWith(key, muted, tag) },
                Background = panelBg, BorderThickness = new Thickness(1),
            };
            ToolTip.SetTip(b, name);
            AutomationProperties.SetName(b, name);
            b.Click += (_, _) => { glyph = key; Refresh(); };
            glyphButtons.Add(b);
            host.Children.Add(b);
        }

        AddGlyph(glyphs, null, $"Normal {kindName} icon");
        foreach (var g in IconCatalog.FolderGlyphs)
            if (!(folder && g.Key == "folder")) AddGlyph(glyphs, g.Key, g.Name);
        foreach (var group in IconCatalog.Groups)
        {
            vendorStack.Children.Add(Label(group));
            var grid = new UniformGrid { Columns = 8, Margin = new Thickness(0, 0, 0, 6) };
            foreach (var m in IconCatalog.VendorMarks.Where(m => m.Group == group)) AddGlyph(grid, m.Key, m.Name);
            vendorStack.Children.Add(grid);
        }

        void AddColor(string? value, string name, IBrush fill)
        {
            var b = new ToggleButton
            {
                Tag = value, Width = 26, Height = 26, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(0),
                CornerRadius = new CornerRadius(13), Content = new Ellipse { Width = 16, Height = 16, Fill = fill },
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent, BorderThickness = new Thickness(2),
            };
            ToolTip.SetTip(b, name);
            AutomationProperties.SetName(b, name);
            b.Click += (_, _) => { hex = value; Refresh(); };
            colorButtons.Add(b);
            colors.Children.Add(b);
        }

        AddColor(null, $"Normal {kindName} colour", AvaloniaIcons.DefaultBrush(tag));
        foreach (var c in IconCatalog.FolderColors)
            if (!string.Equals(c.Hex, IconCatalog.DefaultColor, StringComparison.OrdinalIgnoreCase) || !folder)
                AddColor(c.Hex, c.Name.Replace(" (default)", ""), AvaloniaIcons.FolderBrush(c.Hex));
        Refresh();

        var pick = Dialogs.Choose($"Icon for \"{entry.Name}\"", "Shown in the tree for everyone on this data source.",
            ["OK", "Reset to default", "Cancel"], owner, panel);
        icon = null; color = null;
        if (pick == 1) return true;
        if (pick != 0) return false;
        icon = glyph;
        color = IsVendor(glyph) ? null : hex;
        return true;
    }
}
