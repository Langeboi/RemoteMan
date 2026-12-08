using System.Windows;
using System.Windows.Input;

namespace RemoteMan.App.Views;

/// <summary>
/// Which key presses RemoteMan keeps for itself while a session (terminal, remote desktop, web page) has the keyboard.
/// Everything else goes to the session, so Ctrl+K, Ctrl+W, Ctrl+D, Delete and the like do what they do on the remote
/// side instead of searching, closing the tab, duplicating or deleting the entry.
/// </summary>
internal static class SessionKeys
{
    /// <summary>The press came from inside a session view, or the keyboard is in one.</summary>
    public static bool FromSession(InputEventArgs e, System.Func<DependencyObject, bool> isInSession) =>
        (e.OriginalSource is DependencyObject o && isInSession(o))
        || (Keyboard.FocusedElement is DependencyObject f && isInSession(f));

    /// <summary>Kept in every session: Ctrl+Tab and Ctrl+Shift+Tab switch tabs, so there is always a way out without
    /// the mouse.</summary>
    public static bool IsTabSwitch(Key key, ModifierKeys mods) =>
        key == Key.Tab && (mods == ModifierKeys.Control || mods == (ModifierKeys.Control | ModifierKeys.Shift));

    /// <summary>Kept in an SSH terminal only: Ctrl+Shift+letter chords. A terminal sends Ctrl+Shift+K exactly like
    /// Ctrl+K, so taking the Shift variant away from it costs nothing, while Ctrl+K itself goes to the remote side.</summary>
    public static bool IsTerminalChord(Key key, ModifierKeys mods) =>
        mods == (ModifierKeys.Control | ModifierKeys.Shift) && key is >= Key.A and <= Key.Z;
}

/// <summary>A window shortcut (Window.InputBindings) that stays quiet while a session has the keyboard.</summary>
internal sealed class OutsideSessionKeyGesture(Key key, ModifierKeys modifiers, System.Func<InputEventArgs, bool> inSession)
    : KeyGesture(key, modifiers)
{
    public override bool Matches(object targetElement, InputEventArgs inputEventArgs) =>
        base.Matches(targetElement, inputEventArgs) && !inSession(inputEventArgs);
}
