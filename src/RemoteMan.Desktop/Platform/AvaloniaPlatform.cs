using Avalonia.Input.Platform;
using Avalonia.Media.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RemoteMan.App.Platform;

namespace RemoteMan.Desktop.Platform;

/// <summary>The Avalonia side of <see cref="IUiPlatform"/>: what the shared view models ask of this app.</summary>
public sealed class AvaloniaPlatform : IUiPlatform
{
    private static DispatcherPriority Map(UiPriority p) => p switch
    {
        UiPriority.Background => DispatcherPriority.Background,
        UiPriority.Idle => DispatcherPriority.ApplicationIdle,
        _ => DispatcherPriority.Normal,
    };

    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();
    public void Post(Action action, UiPriority priority = UiPriority.Normal) => Dispatcher.UIThread.Post(action, Map(priority));

    public IUiTimer CreateTimer(TimeSpan interval, Action tick, UiPriority priority = UiPriority.Background)
    {
        var t = new DispatcherTimer(Map(priority)) { Interval = interval };
        t.Tick += (_, _) => tick();
        return new Timer(t);
    }

    private sealed class Timer(DispatcherTimer t) : IUiTimer
    {
        public TimeSpan Interval { get => t.Interval; set => t.Interval = value; }
        public bool IsEnabled => t.IsEnabled;
        public void Start() => t.Start();
        public void Stop() => t.Stop();
    }

    /// <summary>The main window, for the clipboard and file pickers.</summary>
    public static TopLevel? MainTopLevel =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    private static Avalonia.Input.Platform.IClipboard? Clipboard => MainTopLevel?.Clipboard;

    public void SetClipboardText(string text) => _ = Clipboard?.SetTextAsync(text);

    // ---------------- credentials on the clipboard ----------------

    /// <summary>KDE's clipboard history (Klipper) and others skip entries carrying this hint, like Windows' clipboard-history opt-out.</summary>
    private static readonly DataFormat<string> PasswordHint = DataFormat.CreateStringPlatformFormat("x-kde-passwordManagerHint");
    private DispatcherTimer? _clearTimer;
    private string? _ours;

    public TimeSpan CredentialClearAfter { get; } = TimeSpan.FromSeconds(30);

    public void CopyCredential(string text, bool secret) => Put([text], secret);

    /// <summary>User name on the first paste, the password on the ones after (the clipboard is asked for its text at each paste).</summary>
    public void CopyCredentialBoth(string user, string password) => Put([user, password], secret: true);

    private void Put(string[] values, bool secret)
    {
        if (Clipboard is not { } cb) return;
        var served = 0;
        var item = new DataTransferItem();
        item.Set(DataFormat.Text, () =>
        {
            var v = values[Math.Min(served, values.Length - 1)];
            served++;
            return v;
        });
        if (secret) item.Set(PasswordHint, "secret");
        var data = new DataTransfer();
        data.Add(item);
        _ours = values[^1];
        _ = cb.SetDataAsync(data);
        _clearTimer?.Stop();
        if (!secret) return;
        _clearTimer = new DispatcherTimer { Interval = CredentialClearAfter };
        _clearTimer.Tick += async (_, _) =>
        {
            _clearTimer?.Stop();
            try
            {
                // Only clear what is still ours: something copied since stays.
                var now = await cb.TryGetTextAsync();
                if (now is null || values.Contains(now)) await cb.ClearAsync();
            }
            catch (Exception) { }
            _ours = null;
        };
        _clearTimer.Start();
    }

    public void CopyImage(object image)
    {
        if (image is AnimatedGif g) image = g.First;
        if (image is Bitmap b && Clipboard is { } cb) _ = cb.SetBitmapAsync(b);
    }

    // ---------------- files ----------------

    public async Task<string[]> PickFilesAsync(string title, bool multiple)
    {
        if (MainTopLevel?.StorageProvider is not { } sp) return [];
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = multiple });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
    }

    public async Task<string?> PickSaveFileAsync(string title, string fileName, string filterName, string extension)
    {
        if (MainTopLevel?.StorageProvider is not { } sp) return null;
        var o = new FilePickerSaveOptions { Title = title, SuggestedFileName = fileName, DefaultExtension = extension.TrimStart('.') };
        if (extension.Length > 0)
            o.FileTypeChoices = [new FilePickerFileType(filterName.Length > 0 ? filterName : extension.TrimStart('.').ToUpperInvariant() + " file") { Patterns = ["*" + extension] }, FilePickerFileTypes.All];
        var f = await sp.SaveFilePickerAsync(o);
        return f?.TryGetLocalPath();
    }

    // ---------------- values for bindings ----------------

    public object Star(double value) => new GridLength(value, GridUnitType.Star);
    public object Pixels(double value) => new GridLength(value);
    public object Thickness(double left, double top, double right, double bottom) => new Thickness(left, top, right, bottom);

    public object? Brush(string? color) =>
        !string.IsNullOrWhiteSpace(color) && Color.TryParse(color, out var c) ? new ImmutableSolidColorBrush(c) : null;

    public object ThemeBrush(string key) => AvaloniaThemes.GetBrush(key);

    public object FolderGlyph(string? icon) => AvaloniaIcons.FolderGlyph(icon);
    public object FolderBrush(string? color) => AvaloniaIcons.FolderBrush(color);
    public string CredentialsFolderColor => RemoteMan.App.Views.IconCatalog.CredentialsColor;
    public bool IsCustomIcon(string? icon, string? color, bool isFolder) => RemoteMan.App.Views.IconCatalog.IsCustom(icon, color, isFolder);
    public object? RenderIcon(string? icon, string? color, string kindTag) => AvaloniaIcons.Render(icon, color, kindTag);
    public object? RenderConnectedIcon(string? icon, string kindTag) => AvaloniaIcons.RenderConnected(icon, kindTag);
    public string KindName(string kindTag) => RemoteMan.App.Views.IconCatalog.KindName(kindTag);

    public object? LoadImage(byte[] data, int decodeWidth = 0)
    {
        // Animated GIFs play in chat and the GIPHY picker; everything else is a still picture.
        if (decodeWidth == 0 && AnimatedGif.IsGif(data) && AnimatedGif.TryDecode(data) is { } gif) return gif;
        using var ms = new MemoryStream(data);
        var bmp = new Bitmap(ms);
        // Large pictures are scaled down to save memory; small ones stay as they are.
        if (decodeWidth <= 0 || bmp.PixelSize.Width <= decodeWidth) return bmp;
        bmp.Dispose();
        ms.Position = 0;
        return Bitmap.DecodeToWidth(ms, decodeWidth);
    }

    // Sharing an RDP tab's picture needs a screen-sharing engine; Linux has none built in yet (SSH tabs share fine).
    public IScreenShare? CreateScreenShare() => null;
    public string ScreenShareUnavailableReason =>
        "Sharing an RDP tab's picture isn't available on Linux yet. SSH tabs can be shared, and teammates can open the same RDP entry themselves.";
}
