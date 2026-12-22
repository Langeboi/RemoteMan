using Avalonia.Controls;
using Avalonia.Input;
using RemoteMan.App.ViewModels;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>The pinned first tab: counts, favourites, recent entries, Zabbix problems and the biggest folders.</summary>
public partial class DashboardView : UserControl
{
    public DashboardView() => InitializeComponent();

    private void OnEntryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is DashEntry row && DataContext is DashboardViewModel vm)
        {
            vm.ConnectCommand.Execute(row.Id);
            e.Handled = true;
        }
    }
}
