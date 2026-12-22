using System.Windows;
using System.Windows.Media;

namespace RemoteMan.App.Services;

/// <summary>
/// The app's colour themes (the list lives in <see cref="ThemeCatalog"/>, shared with the Avalonia app). Dark.xaml holds
/// the classic teal values; at startup, before any window is built, <see cref="Apply"/> writes the chosen theme's colours
/// over those keys. Everything in the app looks its colours up with StaticResource, so a different theme takes effect on
/// the next start.
/// </summary>
public static class Themes
{
    public const string DefaultId = ThemeCatalog.DefaultId;

    /// <summary>The theme that was applied at startup.</summary>
    public static ThemeDef Current { get; private set; } = null!;

    public static IReadOnlyList<ThemeDef> All => ThemeCatalog.All;
    private static IReadOnlyDictionary<string, string> Classic => ThemeCatalog.Classic;

    /// <summary>Keys whose brush has a different name from the colour (C.Button is the ButtonBg brush).</summary>
    private static readonly Dictionary<string, string> BrushNames = new() { ["Button"] = "ButtonBg" };

    public static ThemeDef Find(string? id) => ThemeCatalog.Find(id);

    /// <summary>The theme's colours as WPF colours.</summary>
    internal static IReadOnlyDictionary<string, Color> Resolve(ThemeDef t) =>
        t.Resolve().ToDictionary(kv => kv.Key, kv => System.Windows.Media.Color.FromArgb(kv.Value.A, kv.Value.R, kv.Value.G, kv.Value.B));

    /// <summary>Writes the theme's colours and brushes over the classic ones. Call before any window is created.</summary>
    public static void Apply(ResourceDictionary appResources, string? id, Shading shading = Shading.Subtle)
    {
        var theme = Find(id);
        Current = theme;
        CurrentShading = shading;
        var target = appResources.MergedDictionaries.FirstOrDefault(d => d.Contains("C.Accent")) ?? appResources;
        foreach (var (key, color) in Resolve(theme))
        {
            target["C." + key] = color;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            target[BrushNames.GetValueOrDefault(key, key)] = brush;
        }
        // Menus share the button colours.
        target["MenuBg"] = target["ButtonBg"];
        target["MenuBorder"] = target["ButtonBorder"];
        var colors = Resolve(theme);
        ApplySystemColors(target, colors);
        ApplyShading(target, colors, shading);
    }

    /// <summary>
    /// Points the Windows system colours at the theme. Stock WPF control templates (and anything a control builds
    /// for itself, like a TextBox's edit menu or a TreeView's selected row) draw with these; left alone they are the
    /// light Windows palette, which is where stray white panels, black text and pale-blue selections came from.
    /// </summary>
    private static void ApplySystemColors(ResourceDictionary target, IReadOnlyDictionary<string, Color> c)
    {
        void Set(ResourceKey brushKey, ResourceKey? colorKey, string name)
        {
            var brush = new SolidColorBrush(c[name]);
            brush.Freeze();
            target[brushKey] = brush;
            if (colorKey is not null) target[colorKey] = c[name];
        }
        Set(SystemColors.WindowBrushKey, SystemColors.WindowColorKey, "Bg");
        Set(SystemColors.WindowTextBrushKey, SystemColors.WindowTextColorKey, "Text");
        Set(SystemColors.ControlBrushKey, SystemColors.ControlColorKey, "Panel");
        Set(SystemColors.ControlTextBrushKey, SystemColors.ControlTextColorKey, "Text");
        Set(SystemColors.ControlLightBrushKey, SystemColors.ControlLightColorKey, "Border");
        Set(SystemColors.ControlLightLightBrushKey, SystemColors.ControlLightLightColorKey, "Panel2");
        Set(SystemColors.ControlDarkBrushKey, SystemColors.ControlDarkColorKey, "Border");
        Set(SystemColors.ControlDarkDarkBrushKey, SystemColors.ControlDarkDarkColorKey, "Bg");
        Set(SystemColors.HighlightBrushKey, SystemColors.HighlightColorKey, "SelectRow");
        Set(SystemColors.HighlightTextBrushKey, SystemColors.HighlightTextColorKey, "TextStrong");
        Set(SystemColors.InactiveSelectionHighlightBrushKey, null, "SelectRow");
        Set(SystemColors.InactiveSelectionHighlightTextBrushKey, null, "TextStrong");
        Set(SystemColors.MenuBrushKey, SystemColors.MenuColorKey, "Button");
        Set(SystemColors.MenuBarBrushKey, SystemColors.MenuBarColorKey, "Button");
        Set(SystemColors.MenuTextBrushKey, SystemColors.MenuTextColorKey, "TextStrong");
        Set(SystemColors.MenuHighlightBrushKey, SystemColors.MenuHighlightColorKey, "MenuHover");
        Set(SystemColors.InfoBrushKey, SystemColors.InfoColorKey, "Button");
        Set(SystemColors.InfoTextBrushKey, SystemColors.InfoTextColorKey, "TextStrong");
        Set(SystemColors.GrayTextBrushKey, SystemColors.GrayTextColorKey, "Faint");
        Set(SystemColors.HotTrackBrushKey, SystemColors.HotTrackColorKey, "Link");
        Set(SystemColors.ActiveBorderBrushKey, SystemColors.ActiveBorderColorKey, "Border");
        Set(SystemColors.InactiveBorderBrushKey, SystemColors.InactiveBorderColorKey, "Border");
        Set(SystemColors.WindowFrameBrushKey, SystemColors.WindowFrameColorKey, "Border");
        Set(SystemColors.AppWorkspaceBrushKey, SystemColors.AppWorkspaceColorKey, "Work");
        Set(SystemColors.ScrollBarBrushKey, SystemColors.ScrollBarColorKey, "Panel");
        Set(SystemColors.ActiveCaptionBrushKey, SystemColors.ActiveCaptionColorKey, "Header");
        Set(SystemColors.InactiveCaptionBrushKey, SystemColors.InactiveCaptionColorKey, "Header");
        Set(SystemColors.ActiveCaptionTextBrushKey, SystemColors.ActiveCaptionTextColorKey, "Text");
        Set(SystemColors.InactiveCaptionTextBrushKey, SystemColors.InactiveCaptionTextColorKey, "Muted");
    }

    /// <summary>The shading that was applied at startup.</summary>
    public static Shading CurrentShading { get; private set; } = Shading.Subtle;

    /// <summary>
    /// Shading is drawn with brushes only (a light wash and highlight line on buttons, an inner shadow in fields, gradient
    /// borders on cards, shadow strips along the title bar and tree). No Effects, which would put sessions in software rendering.
    /// </summary>
    private static void ApplyShading(ResourceDictionary target, IReadOnlyDictionary<string, Color> c, Shading shading)
    {
        static Brush Frozen(Brush b) { b.Freeze(); return b; }
        static Brush Solid(Color x) => Frozen(new SolidColorBrush(x));
        static Brush Vertical(Color top, Color bottom, double stop = 1) =>
            Frozen(new LinearGradientBrush(new GradientStopCollection { new(top, 0), new(bottom, stop) }, new Point(0, 0), new Point(0, 1)));
        static Brush Horizontal(Color left, Color right) =>
            Frozen(new LinearGradientBrush(new GradientStopCollection { new(left, 0), new(right, 1) }, new Point(0, 0), new Point(1, 0)));
        static Color A(Color x, byte alpha) => System.Windows.Media.Color.FromArgb(alpha, x.R, x.G, x.B);

        if (shading == Shading.Flat)
        {
            var none = Solid(Colors.Transparent);
            foreach (var k in new[] { "Depth.Sheen", "Depth.HiLine", "Depth.Inset", "Depth.ShadowDown", "Depth.ShadowRight" }) target[k] = none;
            target["Depth.Header"] = Solid(c["Header"]);
            target["Depth.Card"] = Solid(c["Panel"]);
            target["Depth.CardBorder"] = Solid(c["Border"]);
            target["Depth.CardBorderThickness"] = new Thickness(1);
            target["Depth.ButtonBorder"] = Solid(c["ButtonBorder"]);
            return;
        }

        var raised = shading == Shading.Raised;
        Color white = Colors.White, black = Colors.Black;
        target["Depth.Sheen"] = Vertical(A(white, (byte)(raised ? 0x16 : 0x0B)), A(white, 0));
        target["Depth.HiLine"] = Solid(A(white, (byte)(raised ? 0x1C : 0x0E)));
        target["Depth.Inset"] = Vertical(A(black, (byte)(raised ? 0x66 : 0x40)), A(black, 0), 0.4);
        target["Depth.ShadowDown"] = Vertical(A(black, (byte)(raised ? 0x8C : 0x55)), A(black, 0));
        target["Depth.ShadowRight"] = Horizontal(A(black, (byte)(raised ? 0x70 : 0x40)), A(black, 0));
        target["Depth.Header"] = Vertical(Mix(c["Header"], white, raised ? 0.06 : 0.035), c["Header"]);
        target["Depth.Card"] = Vertical(Mix(c["Panel"], white, raised ? 0.055 : 0.03), c["Panel"], 0.55);
        target["Depth.CardBorder"] = Vertical(Mix(c["Border"], white, raised ? 0.14 : 0.08), Mix(c["Border"], black, raised ? 0.5 : 0.35));
        target["Depth.CardBorderThickness"] = raised ? new Thickness(1, 1, 1, 2) : new Thickness(1);
        target["Depth.ButtonBorder"] = Vertical(Mix(c["ButtonBorder"], white, raised ? 0.1 : 0.06), Mix(c["ButtonBorder"], black, raised ? 0.45 : 0.3));
    }

    /// <summary>A colour of the applied theme, for code that draws its own (charts, the title bar).</summary>
    public static Color GetColor(string key) =>
        Application.Current?.TryFindResource("C." + key) is Color c ? c : Parse(Classic.GetValueOrDefault(key, "#808080"));

    public static Brush GetBrush(string key) =>
        Application.Current?.TryFindResource(BrushNames.GetValueOrDefault(key, key)) as Brush ?? new SolidColorBrush(GetColor(key));

    /// <summary>Whether two colours are hard to tell apart (used to keep chart highlights visible).</summary>
    public static bool IsNear(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) < 90;

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static Color Mix(Color a, Color b, double t) => System.Windows.Media.Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
}
