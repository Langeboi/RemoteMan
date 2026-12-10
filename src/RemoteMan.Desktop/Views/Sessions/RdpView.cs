using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RemoteMan.App.Services;
using RemoteMan.App.ViewModels;
using RemoteMan.Protocols.Linux;
using RemoteMan.Protocols.Rdp;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>
/// RDP tabs on Linux: FreeRDP's X11 client docked into the tab (/parent-window), resized with the tab and asking
/// the server for the new size (+dynamic-resolution). Files: drop them on the strip at the top and they appear on
/// the remote computer as \\tsclient\RemoteMan; the clipboard carries text, pictures and files both ways.
/// </summary>
public sealed class RdpView : Grid
{
    private readonly RdpSessionViewModel _vm;
    private readonly FreeRdpHost _host = new();
    private readonly Border _overlay = new();
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 520 };
    private readonly Button _reconnect = new() { Content = "Reconnect", HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
    private readonly TextBlock _drop = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) };
    private FreeRdpSession? _session;
    private bool _closing, _everConnected;
    private int _reconnects;
    private readonly DispatcherTimer _resize;
    private readonly string _transfer;

    public RdpView(RdpSessionViewModel vm)
    {
        _vm = vm;
        _transfer = Path.Combine(AppPaths.Root, "Transfer", Safe(vm.Entry.Name));
        RowDefinitions = new RowDefinitions("Auto,*");
        Background = Brushes.Black;

        var strip = new Border
        {
            Height = 24,
            Background = (IBrush?)Application.Current?.FindResource("Panel2"),
            Child = _drop,
        };
        _drop.Text = @"Drop files here to copy them to \\tsclient\RemoteMan on the remote computer";
        _drop.Classes.Add("muted");
        DragDrop.SetAllowDrop(strip, true);
        strip.AddHandler(DragDrop.DragOverEvent, (_, e) => { e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None; });
        strip.AddHandler(DragDrop.DropEvent, OnDrop);
        Children.Add(strip);

        SetRow(_host, 1);
        Children.Add(_host);

        var panel = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(_state);
        panel.Children.Add(_reconnect);
        _overlay.Child = panel;
        _overlay.Background = (IBrush?)Application.Current?.FindResource("Bg");
        SetRow(_overlay, 1);
        Children.Add(_overlay);
        _reconnect.Click += (_, _) => { _reconnects = 0; Connect(); };

        _resize = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => { _resize!.Stop(); FitRemote(); });
        _host.Ready += () => Dispatcher.UIThread.Post(Connect, DispatcherPriority.Background);
        _host.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) { _resize.Stop(); _resize.Start(); } };
        vm.Disposed += (_, _) => Close();
        Show($"Connecting to {vm.Via ?? vm.Endpoint.ToString()}…", reconnect: false);
    }

    /// <summary>A folder name FreeRDP's /drive switch takes as is (no commas, colons or slashes).</summary>
    private static string Safe(string name)
    {
        var s = string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')).Trim('_', '.');
        return s.Length == 0 ? "session" : s;
    }

    private static readonly bool Debugging = Environment.GetEnvironmentVariable("REMOTEMAN_DEBUG") == "1";

    private void Show(string text, bool reconnect)
    {
        _state.Text = text;
        _reconnect.IsVisible = reconnect;
        _overlay.IsVisible = true;
    }

    private (int W, int H) PixelSize()
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        return ((int)Math.Round(_host.Bounds.Width * scale), (int)Math.Round(_host.Bounds.Height * scale));
    }

    private void Connect()
    {
        if (_closing || _host.Xid == 0) return;
        if (FreeRdp.FindClient() is null)
        {
            Show("FreeRDP isn't installed.\n\nDebian or Ubuntu: sudo apt install freerdp3-x11\nArch: sudo pacman -S freerdp", reconnect: true);
            return;
        }
        _session?.Dispose();
        Directory.CreateDirectory(_transfer);
        var (w, h) = PixelSize();
        var args = FreeRdp.BuildArguments(_vm.Endpoint, _vm.Credential, _vm.Settings,
            new RdpConnectOptions(GatewayCredential: _vm.GatewayCredential, Title: _vm.Title),
            (ulong)_host.Xid, w, h, _transfer);
        var s = new FreeRdpSession(_vm.Credential, _vm.GatewayCredential);
        _session = s;
        if (Debugging)
        {
            Console.Error.WriteLine("[rdp] " + string.Join(' ', args));
            s.Log += l => Console.Error.WriteLine("[rdp] " + l);
        }
        s.Connected += () => Dispatcher.UIThread.Post(() =>
        {
            if (_session != s || _closing) return;
            _everConnected = true;
            _reconnects = 0;
            _overlay.IsVisible = false;
            _vm.IsReconnecting = false;
            _vm.StatusText = $"RDP {_vm.Via ?? _vm.Endpoint.ToString()}{(_vm.UsedFallback ? " (fallback)" : "")}";
            FitRemote();
        });
        s.Exited += code => Dispatcher.UIThread.Post(() => OnExited(s, code));
        _vm.StatusText = $"RDP connecting to {_vm.Via ?? _vm.Endpoint.ToString()}…";
        try { s.Start(args); }
        catch (Exception ex)
        {
            Show(ex.Message, reconnect: true);
            _vm.StatusText = "RDP failed";
        }
    }

    private async void OnExited(FreeRdpSession s, int code)
    {
        if (_closing || _session != s) return;
        var why = FreeRdp.DescribeExit(code);
        _vm.StatusText = "RDP disconnected";
        // The connection dropped (not a logoff or a refused login): try again, like the Windows app.
        if (FreeRdp.IsNetworkDrop(code) && _vm.AutoReconnect && _everConnected && _reconnects < 5)
        {
            _reconnects++;
            _vm.IsReconnecting = true;
            var wait = TimeSpan.FromSeconds(Math.Min(30, 3 * _reconnects));
            Show($"Connection lost. Reconnecting in {wait.TotalSeconds:0} s (try {_reconnects} of 5)…", reconnect: false);
            await Task.Delay(wait);
            if (_closing || _session != s) return;
            await _vm.RerouteAsync();
            Connect();
            return;
        }
        _vm.IsReconnecting = false;
        Show(why is null ? $"Disconnected from {_vm.Endpoint} (code {code})." : $"Disconnected from {_vm.Endpoint}: {why}", reconnect: true);
        if (!_everConnected && code != 0 && why is not null)
            _vm.ReportProblem(new RemoteMan.Core.Networking.ConnectionProblem("Couldn't connect", why, null, $"FreeRDP exit code {code}"));
    }

    /// <summary>FreeRDP's window inside ours follows the tab's size; it then asks the server for the new resolution.</summary>
    private void FitRemote()
    {
        var (w, h) = PixelSize();
        if (_host.Xid != 0 && w > 0 && h > 0) X11.ResizeChildren(_host.Xid, w, h);
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        Directory.CreateDirectory(_transfer);
        var n = 0;
        foreach (var item in files)
        {
            var path = item.TryGetLocalPath();
            if (path is null) continue;
            try
            {
                if (Directory.Exists(path)) await Task.Run(() => CopyDir(path, Path.Combine(_transfer, Path.GetFileName(path))));
                else await Task.Run(() => File.Copy(path, Path.Combine(_transfer, Path.GetFileName(path)), overwrite: true));
                n++;
            }
            catch (Exception ex) { _drop.Text = ex.Message; return; }
        }
        _drop.Text = n == 1 ? @"Copied 1 item to \\tsclient\RemoteMan" : $@"Copied {n} items to \\tsclient\RemoteMan";
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    private void Close()
    {
        if (_closing) return;
        _closing = true;
        _resize.Stop();
        var s = _session;
        _session = null;
        // SIGTERM and wait off the UI thread: FreeRDP logs off the channel cleanly.
        if (s is not null) _ = Task.Run(s.Dispose);
    }
}

/// <summary>An X11 window in the tab for FreeRDP to dock into.</summary>
public sealed class FreeRdpHost : NativeControlHost
{
    public nint Xid { get; private set; }
    public event Action? Ready;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var h = base.CreateNativeControlCore(parent);
        Xid = h.Handle;
        Ready?.Invoke();
        return h;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Xid = 0;
        base.DestroyNativeControlCore(control);
    }
}

/// <summary>Just enough Xlib to size FreeRDP's window to the tab.</summary>
internal static class X11
{
    private static nint _display;

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XQueryTree(nint d, nint w, out nint root, out nint parent, out nint children, out uint count);
    [DllImport("libX11.so.6")] private static extern int XResizeWindow(nint d, nint w, uint width, uint height);
    [DllImport("libX11.so.6")] private static extern int XFree(nint data);
    [DllImport("libX11.so.6")] private static extern int XFlush(nint d);

    public static void ResizeChildren(nint window, int width, int height)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (_display == 0) _display = XOpenDisplay(0);
            if (_display == 0) return;
            if (XQueryTree(_display, window, out _, out _, out var kids, out var count) == 0) return;
            for (var i = 0; i < count; i++)
                XResizeWindow(_display, Marshal.ReadIntPtr(kids, i * IntPtr.Size), (uint)width, (uint)height);
            if (kids != 0) XFree(kids);
            XFlush(_display);
        }
        catch (Exception) { /* no X (Wayland-only session): FreeRDP keeps its first size */ }
    }
}
