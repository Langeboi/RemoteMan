using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace RemoteMan.Desktop.Views.Editor;

/// <summary>
/// A closed-by-default section on the entry editor's Advanced tab: title, a one-line summary of what's set,
/// and (where the folder can supply it) a "Folder" tick that greys the section out and uses the folder's values.
/// </summary>
public sealed class SettingsSection : ContentControl
{
    public static readonly StyledProperty<string> TitleProperty = AvaloniaProperty.Register<SettingsSection, string>(nameof(Title), "");
    public static readonly StyledProperty<string> SummaryProperty = AvaloniaProperty.Register<SettingsSection, string>(nameof(Summary), "");
    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<SettingsSection, bool>(nameof(IsOpen), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<bool> CanInheritProperty = AvaloniaProperty.Register<SettingsSection, bool>(nameof(CanInherit));
    public static readonly StyledProperty<bool> IsInheritedProperty = AvaloniaProperty.Register<SettingsSection, bool>(nameof(IsInherited), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public string Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Summary { get => GetValue(SummaryProperty); set => SetValue(SummaryProperty, value); }
    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public bool CanInherit { get => GetValue(CanInheritProperty); set => SetValue(CanInheritProperty, value); }
    public bool IsInherited { get => GetValue(IsInheritedProperty); set => SetValue(IsInheritedProperty, value); }

    public static readonly IValueConverter Chevron = new FuncValueConverter<bool, Avalonia.Media.Geometry>(open =>
        Avalonia.Media.Geometry.Parse(open ? "M0,2 L4,6 L8,2" : "M2,0 L6,4 L2,8"));
    public static readonly IValueConverter Dim = new FuncValueConverter<bool, double>(inherited => inherited ? 0.45 : 1.0);
}
