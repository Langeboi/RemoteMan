namespace RemoteMan.App.Views;

/// <summary>A slice of a donut or bar: name, count, brush (from <see cref="Platform.IUiPlatform"/>) and an optional hover note.</summary>
public sealed record ChartSlice(string Name, int Count, object Brush, string? Note = null);

/// <summary>A point on an area chart: one value per stacked series (bottom first), the x label and the hover text.</summary>
public sealed record ChartPoint(double[] Values, string? Label, string Hover);

/// <summary>A column: value, x label (null = no label), hover text, and whether it is the highlighted one (today).</summary>
public sealed record ChartColumn(double Value, string? Label, string Hover, bool Highlight = false);
