using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using RemoteMan.App.Services;

namespace RemoteMan.Desktop.Platform;

/// <summary>
/// Writes the chosen theme (<see cref="ThemeCatalog"/>, the same themes as the Windows app) into the app's resources at
/// startup: "C.Key" colours and "Key" brushes, plus the shading brushes ("Depth.*").
/// </summary>
public static class AvaloniaThemes
{
    public static ThemeDef Current { get; private set; } = ThemeCatalog.Find(null);
    public static Shading CurrentShading { get; private set; } = Shading.Subtle;
    private static readonly Dictionary<string, IBrush> Brushes = new();

    private static readonly Dictionary<string, string> BrushNames = new() { ["Button"] = "ButtonBg" };

    public static Color ToColor(Rgb c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    public static void Apply(IResourceDictionary target, string? id, Shading shading)
    {
        var theme = Current = ThemeCatalog.Find(id);
        CurrentShading = shading;
        var colors = theme.Resolve();
        foreach (var (key, rgb) in colors)
        {
            var color = ToColor(rgb);
            var brush = new ImmutableSolidColorBrush(color);
            target["C." + key] = color;
            target[BrushNames.GetValueOrDefault(key, key)] = brush;
            Brushes[key] = brush;
        }
        // Status colours are the same in every theme (as in Dark.xaml).
        foreach (var (key, hex) in new[] { ("Ok", "#54C08A"), ("Warn", "#E0A84A"), ("Bad", "#E5534B"), ("Presence", "#E3D7A8"), ("KeyIcon", "#D6C25E") })
        {
            if (Brushes.ContainsKey(key)) continue;
            var b = new ImmutableSolidColorBrush(Color.Parse(hex));
            target[key] = b; target["C." + key] = b.Color; Brushes[key] = b;
        }
        target["MenuBg"] = target["ButtonBg"];
        target["MenuBorder"] = target["ButtonBorder"];
        ApplyShading(target, colors, shading);
        ApplyFluent(target, colors);
    }

    /// <summary>Fluent's own keys, so stock parts (menus, scroll bars, text selection, focus) match the theme.</summary>
    private static void ApplyFluent(IResourceDictionary t, IReadOnlyDictionary<string, Rgb> c)
    {
        Color C(string k) => ToColor(c[k]);
        t["SystemAccentColor"] = C("Accent");
        t["SystemAccentColorDark1"] = C("AccentDim");
        t["SystemAccentColorLight1"] = C("Link");
        t["TextControlSelectionHighlightColor"] = new ImmutableSolidColorBrush(C("AccentDim"));
        t["MenuFlyoutPresenterBackground"] = new ImmutableSolidColorBrush(C("Button"));
        t["MenuFlyoutPresenterBorderBrush"] = new ImmutableSolidColorBrush(C("ButtonBorder"));
        t["MenuFlyoutItemBackgroundPointerOver"] = new ImmutableSolidColorBrush(C("MenuHover"));
        t["MenuFlyoutSubItemBackgroundPointerOver"] = new ImmutableSolidColorBrush(C("MenuHover"));
        t["MenuFlyoutItemForeground"] = new ImmutableSolidColorBrush(C("TextStrong"));
        t["ToolTipBackground"] = new ImmutableSolidColorBrush(C("Button"));
        t["ToolTipBorderBrush"] = new ImmutableSolidColorBrush(C("ButtonBorder"));
        t["ToolTipForeground"] = new ImmutableSolidColorBrush(C("TextStrong"));
        t["ScrollBarThumbFill"] = new ImmutableSolidColorBrush(C("Thumb"));
        t["ScrollBarThumbFillPointerOver"] = new ImmutableSolidColorBrush(C("ThumbHover"));
        t["TreeViewItemBackgroundSelected"] = new ImmutableSolidColorBrush(C("SelectRow"));
        t["TreeViewItemBackgroundSelectedPointerOver"] = new ImmutableSolidColorBrush(C("SelectRow"));
        t["TreeViewItemBackgroundPointerOver"] = new ImmutableSolidColorBrush(C("Hover"));
        t["TreeViewItemForeground"] = new ImmutableSolidColorBrush(C("Text"));
        t["TreeViewItemForegroundSelected"] = new ImmutableSolidColorBrush(C("TextStrong"));
        t["ListBoxItemBackgroundSelected"] = new ImmutableSolidColorBrush(C("SelectRow"));
        t["ListBoxItemBackgroundPointerOver"] = new ImmutableSolidColorBrush(C("Hover"));
        t["ComboBoxDropDownBackground"] = new ImmutableSolidColorBrush(C("Button"));
        t["ComboBoxDropDownBorderBrush"] = new ImmutableSolidColorBrush(C("ButtonBorder"));
        t["FlyoutPresenterBackground"] = new ImmutableSolidColorBrush(C("Button"));
        t["FlyoutBorderThemeBrush"] = new ImmutableSolidColorBrush(C("ButtonBorder"));
    }

    private static void ApplyShading(IResourceDictionary t, IReadOnlyDictionary<string, Rgb> c, Shading shading)
    {
        static IBrush Solid(Rgb x) => new ImmutableSolidColorBrush(ToColor(x));
        static IBrush Vertical(Rgb top, Rgb bottom, double stop = 1) => new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(ToColor(top), 0), new GradientStop(ToColor(bottom), stop) },
        }.ToImmutable();
        static IBrush Horizontal(Rgb left, Rgb right) => new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = { new GradientStop(ToColor(left), 0), new GradientStop(ToColor(right), 1) },
        }.ToImmutable();

        if (shading == Shading.Flat)
        {
            foreach (var k in new[] { "Depth.Sheen", "Depth.HiLine", "Depth.Inset", "Depth.ShadowDown", "Depth.ShadowRight" }) t[k] = Solid(Rgb.Transparent);
            t["Depth.Header"] = Solid(c["Header"]);
            t["Depth.Card"] = Solid(c["Panel"]);
            t["Depth.CardBorder"] = Solid(c["Border"]);
            t["Depth.ButtonBorder"] = Solid(c["ButtonBorder"]);
            return;
        }
        var raised = shading == Shading.Raised;
        Rgb white = Rgb.White, black = Rgb.Black;
        t["Depth.Sheen"] = Vertical(white.WithAlpha((byte)(raised ? 0x16 : 0x0B)), white.WithAlpha(0));
        t["Depth.HiLine"] = Solid(white.WithAlpha((byte)(raised ? 0x1C : 0x0E)));
        t["Depth.Inset"] = Vertical(black.WithAlpha((byte)(raised ? 0x66 : 0x40)), black.WithAlpha(0), 0.4);
        t["Depth.ShadowDown"] = Vertical(black.WithAlpha((byte)(raised ? 0x8C : 0x55)), black.WithAlpha(0));
        t["Depth.ShadowRight"] = Horizontal(black.WithAlpha((byte)(raised ? 0x70 : 0x40)), black.WithAlpha(0));
        t["Depth.Header"] = Vertical(Rgb.Mix(c["Header"], white, raised ? 0.06 : 0.035), c["Header"]);
        t["Depth.Card"] = Vertical(Rgb.Mix(c["Panel"], white, raised ? 0.055 : 0.03), c["Panel"], 0.55);
        t["Depth.CardBorder"] = Vertical(Rgb.Mix(c["Border"], white, raised ? 0.14 : 0.08), Rgb.Mix(c["Border"], black, raised ? 0.5 : 0.35));
        t["Depth.ButtonBorder"] = Vertical(Rgb.Mix(c["ButtonBorder"], white, raised ? 0.1 : 0.06), Rgb.Mix(c["ButtonBorder"], black, raised ? 0.45 : 0.3));
    }

    public static IBrush GetBrush(string key) =>
        Brushes.TryGetValue(key, out var b) ? b
        : Application.Current?.TryGetResource(BrushNames.GetValueOrDefault(key, key), null, out var r) == true && r is IBrush rb ? rb
        : new ImmutableSolidColorBrush(Colors.Gray);

    public static Color GetColor(string key) => GetBrush(key) is ISolidColorBrush s ? s.Color : Colors.Gray;
}
