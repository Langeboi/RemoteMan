using Avalonia.Data.Converters;
using Avalonia.Media;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views;

/// <summary>Small converters the views share.</summary>
public static class Conv
{
    /// <summary>Protocol tag (SSH, RDP, WEB…) to its outline glyph.</summary>
    public static readonly IValueConverter KindGlyph =
        new FuncValueConverter<string?, Geometry>(t => AvaloniaIcons.KindGeometry(t ?? "DIR"));

    /// <summary>The view models hand out platform objects typed as object (brushes, images, geometry).</summary>
    public static readonly IValueConverter AsBrush = new FuncValueConverter<object?, IBrush?>(o => o as IBrush);
    public static readonly IValueConverter AsImage = new FuncValueConverter<object?, IImage?>(o => o as IImage);
    public static readonly IValueConverter AsGeometry = new FuncValueConverter<object?, Geometry?>(o => o as Geometry);

    public static readonly IValueConverter Italic =
        new FuncValueConverter<bool, FontStyle>(b => b ? FontStyle.Italic : FontStyle.Normal);
    public static readonly IValueConverter Bold =
        new FuncValueConverter<bool, FontWeight>(b => b ? FontWeight.SemiBold : FontWeight.Normal);
    public static readonly IValueConverter NotZero = new FuncValueConverter<int, bool>(n => n != 0);
    public static readonly IValueConverter Faded = new FuncValueConverter<bool, double>(b => b ? 0.55 : 1.0);
    public static readonly IValueConverter HexBrush =
        new FuncValueConverter<string?, IBrush?>(h => h is { Length: > 0 } && Color.TryParse(h, out var c) ? new SolidColorBrush(c) : null);

    // Zabbix health and Oxidized backup glyphs on tree rows (same drawings as the Windows app).
    private static readonly Dictionary<string, Geometry> HealthShapes = new()
    {
        ["warn"] = Geometry.Parse("M8,2 L14.5,13.5 H1.5 Z M8,6.5 V9.5 M8,11.6 V11.8"),
        ["high"] = Geometry.Parse("M5.5,1.5 H10.5 L14.5,5.5 V10.5 L10.5,14.5 H5.5 L1.5,10.5 V5.5 Z M8,4.8 V8.8 M8,11 V11.2"),
        ["unreach"] = Geometry.Parse("M12.6,8.2 L13.7,7 A3.3,3.3 0 0 0 9,2.3 L7.9,3.5 M3.4,7.8 L2.3,9 A3.3,3.3 0 0 0 7,13.7 L8.1,12.5 M5.3,1.5 V3.3 M1.5,5.3 H3.3 M10.7,12.7 V14.5 M12.7,10.7 H14.5"),
        ["info"] = Geometry.Parse("M14.5,8 A6.5,6.5 0 1 1 1.5,8 A6.5,6.5 0 1 1 14.5,8 Z M8,7.5 V11.5 M8,4.6 V4.8"),
    };
    private static readonly Geometry BackupBox = Geometry.Parse("M2.5,3.5 H13.5 V6.5 H2.5 Z M3.5,6.5 V12.5 H12.5 V6.5 M6.5,9 H9.5");
    private static readonly Geometry BackupFail = Geometry.Parse("M2.5,3.5 H13.5 V6.5 H2.5 Z M3.5,6.5 V12.5 H12.5 V6.5 M6.6,8.3 L9.4,11.1 M9.4,8.3 L6.6,11.1");

    public static readonly IValueConverter HealthShape = new FuncValueConverter<string?, Geometry?>(t => t is not null && HealthShapes.TryGetValue(t, out var g) ? g : null);
    public static readonly IValueConverter HealthBrush = new FuncValueConverter<string?, IBrush?>(t => AvaloniaThemes.GetBrush(t switch
    {
        "warn" => "Warn", "high" => "Bad", "info" => "Link", _ => "Muted",
    }));
    public static readonly IValueConverter HealthShown = new FuncValueConverter<string?, bool>(t => t is not null && HealthShapes.ContainsKey(t));
    public static readonly IValueConverter BackupShape = new FuncValueConverter<string?, Geometry?>(t => t == "fail" ? BackupFail : BackupBox);
    public static readonly IValueConverter BackupBrush = new FuncValueConverter<string?, IBrush?>(t => AvaloniaThemes.GetBrush(t == "fail" ? "Warn" : "Muted"));
    public static readonly IValueConverter BackupShown = new FuncValueConverter<string?, bool>(t => t is "fail" or "stale");
    public static readonly IValueConverter ConnBrush = new FuncValueConverter<string?, IBrush?>(t => AvaloniaThemes.GetBrush(t switch { "ok" => "Ok", "bad" => "Bad", _ => "Faint" }));
}
