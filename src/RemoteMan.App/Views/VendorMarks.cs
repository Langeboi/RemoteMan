using System.Windows;
using System.Windows.Media;

namespace RemoteMan.App.Views;

/// <summary>
/// Vendor and product marks for entry and folder icons: small filled drawings on a 16x16 grid, in each vendor's own colours.
/// Simplified for 16 px, so they are recognisable but not the exact logos. They ignore the icon colour, except when connected: then <see cref="Mark.Tinted"/> recolours them in the theme's connected green.
/// Generated from a small layer list (fill, stroke, stroke width, path); paths use the even-odd fill rule.
/// </summary>
public static class VendorMarks
{
    public sealed record Mark(string Key, string Name, string Group, string Keywords, DrawingGroup Drawing)
    {
        internal IReadOnlyList<IconCatalog.LayerDef> Layers { get; init; } = [];

        /// <summary>
        /// The mark recoloured in one hue (used for the "connected" state): every layer takes the tint's hue and saturation
        /// but keeps its own lightness, so white details, dark tiles and two-tone shading still read and the shape stays recognisable.
        /// </summary>
        public DrawingGroup Tinted(Color tint) => Build(Layers, c => Retint(c, tint));
    }

    /// <summary>Picker sections, in display order.</summary>
    public static IReadOnlyList<string> Groups => IconCatalog.Groups;

    public static readonly IReadOnlyList<Mark> All = IconCatalog.VendorMarks
        .Select(d => new Mark(d.Key, d.Name, d.Group, d.Keywords, Build(d.Layers, c => c)) { Layers = d.Layers }).ToList();

    public static Mark? Find(string? key) => key is null ? null : All.FirstOrDefault(m => m.Key == key);

    private static DrawingGroup Build(IReadOnlyList<IconCatalog.LayerDef> layers, Func<Color, Color> map)
    {
        var g = new DrawingGroup();
        foreach (var l in layers)
        {
            var geo = Geometry.Parse(l.Data);
            geo.Freeze();
            var pen = l.Stroke is null ? null : new Pen(Brush(map(Parse(l.Stroke))), l.Width)
            {
                StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round,
            };
            pen?.Freeze();
            g.Children.Add(new GeometryDrawing(l.Fill is null ? null : Brush(map(Parse(l.Fill))), pen, geo));
        }
        g.ClipGeometry = new RectangleGeometry(new Rect(0, 0, 16, 16));
        g.Freeze();
        return g;
    }

    private static Color Retint(Color c, Color tint)
    {
        var r = IconCatalog.Retint(new RemoteMan.App.Services.Rgb(c.R, c.G, c.B, c.A), new RemoteMan.App.Services.Rgb(tint.R, tint.G, tint.B, tint.A));
        return Color.FromArgb(r.A, r.R, r.G, r.B);
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static SolidColorBrush Brush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
