using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteMan.App.Platform;
using RemoteMan.App.Views;

namespace RemoteMan.App.Services;

/// <summary>The WPF side of <see cref="IUiPlatform"/>: what the shared view models ask of the Windows app.</summary>
public sealed class WpfPlatform : IUiPlatform
{
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;

    private static DispatcherPriority Map(UiPriority p) => p switch
    {
        UiPriority.Background => DispatcherPriority.Background,
        UiPriority.Idle => DispatcherPriority.ApplicationIdle,
        _ => DispatcherPriority.Normal,
    };

    public bool CheckAccess() => _ui.CheckAccess();
    public void Post(Action action, UiPriority priority = UiPriority.Normal) => _ui.BeginInvoke(Map(priority), action);

    public IUiTimer CreateTimer(TimeSpan interval, Action tick, UiPriority priority = UiPriority.Background) =>
        new Timer(new DispatcherTimer(interval, Map(priority), (_, _) => tick(), _ui) { IsEnabled = false });

    private sealed class Timer(DispatcherTimer t) : IUiTimer
    {
        public TimeSpan Interval { get => t.Interval; set => t.Interval = value; }
        public bool IsEnabled => t.IsEnabled;
        public void Start() => t.Start();
        public void Stop() => t.Stop();
    }

    public void SetClipboardText(string text) => Clipboard.SetDataObject(text, true);
    public void CopyCredential(string text, bool secret) => WpfCredentialClipboard.CopyText(text, secret);
    public void CopyCredentialBoth(string user, string password) => WpfCredentialClipboard.CopyBoth(user, password);
    public TimeSpan CredentialClearAfter => WpfCredentialClipboard.ClearAfter;
    public void CopyImage(object image) { if (image is BitmapSource b) Clipboard.SetImage(b); }

    public Task<string[]> PickFilesAsync(string title, bool multiple)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Multiselect = multiple, CheckFileExists = true };
        return Task.FromResult(dlg.ShowDialog(Application.Current?.MainWindow) == true ? dlg.FileNames : []);
    }

    public Task<string?> PickSaveFileAsync(string title, string fileName, string filterName, string extension)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Title = title, FileName = fileName };
        if (extension.Length > 0)
        {
            dlg.Filter = $"{(filterName.Length > 0 ? filterName : extension.TrimStart('.').ToUpperInvariant() + " file")}|*{extension}|All files|*.*";
            dlg.DefaultExt = extension;
        }
        return Task.FromResult(dlg.ShowDialog(Application.Current?.MainWindow) == true ? dlg.FileName : null);
    }

    public object Star(double value) => new GridLength(value, GridUnitType.Star);
    public object Pixels(double value) => new GridLength(value);
    public object Thickness(double left, double top, double right, double bottom) => new Thickness(left, top, right, bottom);

    public object? Brush(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return null;
        try
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            b.Freeze();
            return b;
        }
        catch (FormatException) { return null; }
    }

    public object ThemeBrush(string key) => Themes.GetBrush(key);

    public object FolderGlyph(string? icon) => FolderIcons.GlyphFor(icon);
    public object FolderBrush(string? color) => FolderIcons.BrushFor(color);
    public string CredentialsFolderColor => FolderIcons.CredentialsColor;
    public bool IsCustomIcon(string? icon, string? color, bool isFolder) => EntryIcons.IsCustom(icon, color, isFolder);
    public object? RenderIcon(string? icon, string? color, string kindTag) => EntryIcons.Render(icon, color, kindTag);
    public object? RenderConnectedIcon(string? icon, string kindTag) => EntryIcons.RenderConnected(icon, kindTag);
    public string KindName(string kindTag) => EntryIcons.KindName(kindTag);

    public object? LoadImage(byte[] data, int decodeWidth = 0)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = new MemoryStream(data);   // kept open: GIF frames are read from it
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
        bmp.EndInit();
        return bmp;
    }

    public IScreenShare? CreateScreenShare() => WindowsScreenShare.IsAvailable ? new WindowsScreenShare() : null;
    public string ScreenShareUnavailableReason => "Windows Desktop Sharing isn't available on this PC.";
}
