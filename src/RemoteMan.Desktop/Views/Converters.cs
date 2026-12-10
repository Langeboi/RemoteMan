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
}
