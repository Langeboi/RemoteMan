using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using RemoteMan.App.Services;
using RemoteMan.App.Views;

namespace RemoteMan.Desktop.Platform;

/// <summary>Folder glyphs, custom entry icons and vendor marks (<see cref="IconCatalog"/>) as Avalonia geometry and images.</summary>
public static class AvaloniaIcons
{
    private static readonly Dictionary<string, Geometry> Geometries = new();
    private static readonly Dictionary<(string?, string?, string), IImage> Cache = new();

    /// <summary>The protocol glyphs (same paths as Dark.xaml's Icon.* resources).</summary>
    public static readonly IReadOnlyDictionary<string, string> KindPaths = new Dictionary<string, string>
    {
        ["RDP"] = "M1.5,2.5 H14.5 V11.5 H1.5 Z M5,14.5 H11 M8,11.5 V14.5",
        ["SSH"] = "M1.5,2.5 H14.5 V13.5 H1.5 Z M4,6 L6.5,8 L4,10 M8,10.5 H11.5",
        ["WEB"] = "M14.5,8 A6.5,6.5 0 1 1 1.5,8 A6.5,6.5 0 1 1 14.5,8 Z M1.5,8 H14.5 M8,1.5 C5,4.5 5,11.5 8,14.5 M8,1.5 C11,4.5 11,11.5 8,14.5",
        ["VNC"] = "M1.5,9.5 V1.5 H10.5 V4.5 M4.5,4.5 H14.5 V12.5 H4.5 Z M7,14.5 H12",
        ["KEY"] = "M8,10.5 A3,3 0 1 1 2,10.5 A3,3 0 1 1 8,10.5 Z M7.2,8.3 L14,1.5 M11.5,4 L13.5,6 M9.8,5.7 L11.3,7.2",
        ["TEL"] = "M1.5,2.5 h13 v11 h-13 z M4,6.5 h4 M6,6.5 V11 M9.5,10.5 h2.5",
        ["SER"] = "M2,5 h12 l-1.5,6 h-9 z M5,7.5 h0.01 M8,7.5 h0.01 M11,7.5 h0.01 M6,9.5 h0.01 M10,9.5 h0.01",
        ["SFTP"] = "M1.5,4 h4.5 l1.5,1.5 h7 v8 h-13 z M6,10.5 h4 M8.5,9 l1.5,1.5 L8.5,12",
        ["FTP"] = "M1.5,4 h4.5 l1.5,1.5 h7 v8 h-13 z M8,8 v4 M6,10 l2,2 l2,-2",
        ["PVE"] = "M1.5,3.5 h13 v8 h-13 z M4,7.5 h2 M10,6 l2,1.5 l-2,1.5 M5,14.5 h6",
        ["PS"] = "M1.5,2.5 h13 v11 h-13 z M1.5,4.5 h13 M4,7 l3,2 l-3,2 M8,11.5 h4",
        ["WBX"] = "M2,3.5 h12 v9 h-12 z M2,6 h12 M4.5,9 h2 M9.5,9 h2 M4.5,10.8 h7",
        ["DASH"] = "M1.5,1.5 h5.5 v6 h-5.5 z M9,1.5 h5.5 v3.5 h-5.5 z M9,7 h5.5 v7.5 h-5.5 z M1.5,9.5 h5.5 v5 h-5.5 z",
        ["NEWS"] = "M8,1.5 L9.4,6.6 L14.5,8 L9.4,9.4 L8,14.5 L6.6,9.4 L1.5,8 L6.6,6.6 Z M13,1.5 v3 M11.5,3 h3",
        ["DIR"] = "M1.5,3.5 h4.5 l1.5,1.5 h7 v8 h-13 z",
        ["DB"] = "M2.5,3.5 c0,-1.1 2.5,-2 5.5,-2 s5.5,0.9 5.5,2 s-2.5,2 -5.5,2 s-5.5,-0.9 -5.5,-2 z M2.5,3.5 v9 c0,1.1 2.5,2 5.5,2 s5.5,-0.9 5.5,-2 v-9 M2.5,8 c0,1.1 2.5,2 5.5,2 s5.5,-0.9 5.5,-2",
    };

    public static Geometry Parse(string data)
    {
        lock (Geometries)
        {
            if (!Geometries.TryGetValue(data, out var g)) Geometries[data] = g = Geometry.Parse(data);
            return g;
        }
    }

    public static Geometry KindGeometry(string kindTag) =>
        Parse(KindPaths.TryGetValue(kindTag, out var p) ? p : KindPaths["DIR"]);

    public static Geometry FolderGlyph(string? key) => Parse((IconCatalog.FindGlyph(key) ?? IconCatalog.FolderGlyphs[0]).Data);

    public static IBrush FolderBrush(string? hex) =>
        !string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var c) ? new ImmutableSolidColorBrush(c) : new ImmutableSolidColorBrush(Color.Parse(IconCatalog.DefaultColor));

    public static IBrush DefaultBrush(string kindTag) => kindTag switch
    {
        "DIR" => FolderBrush(IconCatalog.DefaultColor),
        "KEY" => AvaloniaThemes.GetBrush("KeyIcon"),
        _ => AvaloniaThemes.GetBrush("EntryIcon"),
    };

    public static IImage Render(string? icon, string? color, string kindTag)
    {
        var key = (icon, color?.ToUpperInvariant(), kindTag);
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var hit)) return hit;
            var img = RenderWith(icon, string.IsNullOrEmpty(color) ? DefaultBrush(kindTag) : FolderBrush(color), kindTag, null);
            return Cache[key] = img;
        }
    }

    public static IImage RenderConnected(string? icon, string kindTag)
    {
        var ok = AvaloniaThemes.GetColor("Ok");
        var key = (icon, "OK:" + ok, kindTag);
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var hit)) return hit;
            var img = RenderWith(icon, new ImmutableSolidColorBrush(ok), kindTag, new Rgb(ok.R, ok.G, ok.B));
            return Cache[key] = img;
        }
    }

    public static IImage RenderWith(string? icon, IBrush stroke, string kindTag, Rgb? tint = null)
    {
        var group = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, 16, 16)) };
        if (IconCatalog.FindMark(icon) is { } mark)
        {
            foreach (var l in mark.Layers)
            {
                IBrush? B(string? hex)
                {
                    if (hex is null) return null;
                    var c = Rgb.Parse(hex);
                    if (tint is { } t) c = IconCatalog.Retint(c, t);
                    return new ImmutableSolidColorBrush(AvaloniaThemes.ToColor(c));
                }
                var geo = Parse(l.Data);
                if (geo is PathGeometry pg) pg.FillRule = FillRule.EvenOdd;
                var pen = l.Stroke is null ? null : new Pen(B(l.Stroke), l.Width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                group.Children.Add(new GeometryDrawing { Brush = B(l.Fill), Pen = pen, Geometry = geo });
            }
        }
        else
        {
            var geo = IconCatalog.FindGlyph(icon) is { } g ? Parse(g.Data) : KindGeometry(kindTag);
            group.Children.Add(new GeometryDrawing { Pen = new Pen(stroke, 1.3, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Geometry = geo });
        }
        return new DrawingImage(group);
    }
}
