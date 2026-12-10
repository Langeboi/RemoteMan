namespace RemoteMan.App.Platform;

public enum UiPriority { Normal, Background, Idle }

/// <summary>A timer that ticks on the UI thread (DispatcherTimer in both toolkits).</summary>
public interface IUiTimer
{
    TimeSpan Interval { get; set; }
    bool IsEnabled { get; }
    void Start();
    void Stop();
}

/// <summary>
/// Sharing a remote desktop tab's picture with teammates. Windows: Windows Desktop Sharing; other platforms return
/// null from <see cref="IUiPlatform.CreateScreenShare"/> until they have one.
/// </summary>
public interface IScreenShare : IDisposable
{
    string ConnectionString { get; }
    string Password { get; }
    int Port { get; }
    IReadOnlyList<(string Address, int Port)> Listeners { get; }
    event Action<string>? ViewerConnected;
    event Action<string>? ViewerLeft;
    /// <summary>Starts sharing the native window <paramref name="window"/> (the RDP view).</summary>
    void Start(nint window);
    /// <summary>Follows the window as it moves; returns true while it is hidden (the picture is paused then).</summary>
    bool Follow(nint window, bool tabActive);
    void SetController(string? participantId);
}

/// <summary>What the view models need from the UI toolkit. WPF (Windows) and Avalonia (Windows, Linux) each implement it.</summary>
public interface IUiPlatform
{
    bool CheckAccess();
    void Post(Action action, UiPriority priority = UiPriority.Normal);
    IUiTimer CreateTimer(TimeSpan interval, Action tick, UiPriority priority = UiPriority.Background);

    void SetClipboardText(string text);
    /// <summary>Copies a user name, password or code: kept out of clipboard history, cleared after <see cref="CredentialClearAfter"/> when secret.</summary>
    void CopyCredential(string text, bool secret);
    /// <summary>User name for the first paste, password for the second.</summary>
    void CopyCredentialBoth(string user, string password);
    TimeSpan CredentialClearAfter { get; }
    void CopyImage(object image);

    Task<string[]> PickFilesAsync(string title, bool multiple);
    Task<string?> PickSaveFileAsync(string title, string fileName, string filterName, string extension);

    // Layout values the views bind to (GridLength and Thickness are different types in each toolkit).
    object Star(double value);
    object Pixels(double value);
    object Thickness(double left, double top, double right, double bottom);

    /// <summary>A brush for "#RRGGBB" (null when it doesn't parse).</summary>
    object? Brush(string? color);
    /// <summary>A brush from the current theme ("Ok", "Warn", "Muted", …).</summary>
    object ThemeBrush(string key);

    object FolderGlyph(string? icon);
    object FolderBrush(string? color);
    string CredentialsFolderColor { get; }
    bool IsCustomIcon(string? icon, string? color, bool isFolder);
    object? RenderIcon(string? icon, string? color, string kindTag);
    object? RenderConnectedIcon(string? icon, string kindTag);
    string KindName(string kindTag);

    /// <summary>An image the views can show, from PNG/JPEG/GIF bytes, decoded at most <paramref name="decodeWidth"/> wide (0 = full size).</summary>
    object? LoadImage(byte[] data, int decodeWidth = 0);

    IScreenShare? CreateScreenShare();
    /// <summary>Why <see cref="CreateScreenShare"/> returns null here, for the message.</summary>
    string ScreenShareUnavailableReason { get; }
}

/// <summary>The platform the app runs on; set once at startup, before any view model is made.</summary>
public static class Ui
{
    public static IUiPlatform Platform { get; set; } = null!;

    public static void Post(Action action, UiPriority priority = UiPriority.Normal) => Platform.Post(action, priority);

    public static IUiTimer Timer(TimeSpan interval, Action tick, UiPriority priority = UiPriority.Background) =>
        Platform.CreateTimer(interval, tick, priority);

    /// <summary>Runs on the UI thread: at once when already on it, else posted.</summary>
    public static void Run(Action action)
    {
        if (Platform is null || Platform.CheckAccess()) action();
        else Platform.Post(action);
    }
}
