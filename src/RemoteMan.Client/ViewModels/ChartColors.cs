namespace RemoteMan.App.Views;

/// <summary>Categorical hues for chart series and slices, in fixed order (validated for the dark surface).</summary>
public static class ChartColors
{
    public static readonly string[] SeriesHex = ["#3987e5", "#d95926", "#199e70", "#c98500", "#d55181"];
    public const string OtherHex = "#5B636C";

    public static object Series(int i) => Platform.Ui.Platform.Brush(SeriesHex[i])!;
    public static object Other => Platform.Ui.Platform.Brush(OtherHex)!;
}
