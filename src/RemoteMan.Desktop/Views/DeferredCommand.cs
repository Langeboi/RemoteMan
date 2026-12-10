using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace RemoteMan.Desktop.Views;

/// <summary>
/// Menu commands run after the menu has closed. The shared view models open their dialogs synchronously
/// (a nested frame), and a menu item that runs its command inline would leave the menu open on top of the dialog.
/// </summary>
public sealed class DeferredCommand(ICommand inner) : ICommand
{
    public ICommand Inner { get; } = inner;

    public event EventHandler? CanExecuteChanged
    {
        add => Inner.CanExecuteChanged += value;
        remove => Inner.CanExecuteChanged -= value;
    }

    public bool CanExecute(object? parameter) => Inner.CanExecute(parameter);

    public void Execute(object? parameter) =>
        Dispatcher.UIThread.Post(() => { if (Inner.CanExecute(parameter)) Inner.Execute(parameter); }, DispatcherPriority.Background);

    /// <summary>Wraps every menu item's command, in menus, flyouts and context menus alike.</summary>
    public static void Install() =>
        MenuItem.CommandProperty.Changed.AddClassHandler<MenuItem>((m, e) =>
        {
            if (e.NewValue is ICommand c and not DeferredCommand) m.Command = new DeferredCommand(c);
        });
}
