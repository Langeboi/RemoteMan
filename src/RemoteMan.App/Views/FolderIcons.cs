using System.Windows.Media;

namespace RemoteMan.App.Views;

/// <summary>The glyphs and colours a folder can have (16px line icons, same style as the protocol icons).</summary>
public static class FolderIcons
{
    public sealed record Glyph16(string Key, string Name, Geometry Data);
    public sealed record Swatch(string Name, string Hex, Brush Brush);

    public const string DefaultColor = IconCatalog.DefaultColor;
    /// <summary>Soft orange of the keys on a Credentials folder.</summary>
    public const string CredentialsColor = IconCatalog.CredentialsColor;

    public static readonly IReadOnlyList<Glyph16> Glyphs = IconCatalog.FolderGlyphs.Select(g => G(g.Key, g.Name, g.Data)).ToList();

    public static readonly IReadOnlyList<Swatch> Colors = IconCatalog.FolderColors.Select(s => S(s.Name, s.Hex)).ToList();

    public static Geometry GlyphFor(string? key) => (Glyphs.FirstOrDefault(g => g.Key == key) ?? Glyphs[0]).Data;

    public static Brush BrushFor(string? hex)
    {
        if (Colors.FirstOrDefault(c => string.Equals(c.Hex, hex, StringComparison.OrdinalIgnoreCase)) is { } known) return known.Brush;
        try { if (!string.IsNullOrWhiteSpace(hex)) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; } }
        catch (FormatException) { }
        return Colors[0].Brush;
    }

    private static Glyph16 G(string key, string name, string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return new Glyph16(key, name, g);
    }

    private static Swatch S(string name, string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return new Swatch(name, hex, b);
    }
}
