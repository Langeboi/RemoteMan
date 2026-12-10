using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using RemoteMan.App.ViewModels;
using RemoteMan.Core.Model;
using RemoteMan.Protocols.Web;

namespace RemoteMan.Desktop.Views.Sessions;

/// <summary>
/// Web tabs: the system web engine (WebKitGTK on Linux), with self-signed certificates accepted when the entry
/// says so and the login filled in. Proxmox consoles sign in through the API like on Windows.
/// </summary>
public sealed class WebView : Border
{
    private readonly WebSessionViewModel _vm;
    private readonly NativeWebView _web = new();
    private readonly HashSet<string> _hosts;
    private string? _fill;
    private bool _started, _reported, _closed;

    public WebView(WebSessionViewModel vm)
    {
        _vm = vm;
        Child = _web;
        _hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { vm.Endpoint.Host };
        if (Uri.TryCreate(vm.Settings.Url, UriKind.Absolute, out var u)) _hosts.Add(u.Host);
        foreach (var ep in vm.Entry.Endpoints) _hosts.Add(ep.Host);
        var s = vm.Settings;
        if (s.AutoFill && vm.Credential.Password is not null && !vm.Credential.UseWindowsLogin)
            _fill = AutoFillScript.Build(vm.Credential.UserName, vm.Credential.Password,
                new AutoLoginOptions(_hosts, s.AutoSubmit, Blank(s.UserFieldSelector), Blank(s.PasswordFieldSelector), Blank(s.SubmitSelector),
                    Totp: s.FillTotp && vm.Credential.TotpSecret is { Length: > 0 }));

        _web.NavigationCompleted += OnNavigated;
        _web.NewWindowRequested += (_, e) => { e.Handled = true; if (e.Request is { } r) _web.Navigate(r); };
        vm.Disposed += (_, _) => { _closed = true; Child = null; };
        vm.FocusRequested += () => { if (vm.TakeFocus()) _web.Focus(); };
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(Start, DispatcherPriority.Background);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private async void Start()
    {
        if (_started || _closed) return;
        _started = true;
        if (_vm.Settings.IgnoreCertificateErrors) WebKit.IgnoreTlsErrors(_web);
        var target = _vm.Entry.Kind == EntryKind.Proxmox
            ? $"https://{_vm.Endpoint.Host}:{(_vm.Endpoint.Port > 0 ? _vm.Endpoint.Port : 8006)}/"
            : WebSettings.NormalizeUrl(_vm.Settings.Url);
        if (_vm.Entry.Kind == EntryKind.Proxmox)
        {
            // Proxmox: the API ticket goes in as the page's cookie, so the console opens signed in.
            try
            {
                _vm.StatusText = "Signing in to Proxmox…";
                var ticket = await RemoteMan.Protocols.Proxmox.ProxmoxConsole.GetTicketAsync(_vm.Endpoint, _vm.Credential, _vm.Settings.IgnoreCertificateErrors);
                _fill = $"document.cookie = 'PVEAuthCookie={Uri.EscapeDataString(ticket)}; path=/; secure'; if (!sessionStorage.rmPve) {{ sessionStorage.rmPve = 1; location.reload(); }}";
                _vm.StatusText = "";
            }
            catch (Exception ex)
            {
                _vm.StatusText = ex.Message;
                _vm.ReportProblem(RemoteMan.Core.Networking.ConnectionProblem.FromException(ex, EntryKind.Proxmox));
            }
        }
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri)) _web.Navigate(uri);
        else _vm.ReportProblem(new("Not a web address", $"\"{target}\" isn't an address the browser can open.", "Check the address on the entry.", null));
        if (_vm.TakeFocus()) _web.Focus();
    }

    private async void OnNavigated(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (_closed) return;
        if (!e.IsSuccess)
        {
            if (_reported) return;
            _reported = true;
            _vm.ReportProblem(new("Page didn't load", "The page failed to load.", "Check the address, or whether the site is up and reachable from here.", null));
            return;
        }
        try
        {
            if (await _web.InvokeScript("document.title") is { Length: > 0 } title) _vm.StatusText = title.Trim('"');
            if (_fill is not null) await _web.InvokeScript(_fill);
        }
        catch (Exception) { /* page went away */ }
    }
}

/// <summary>WebKitGTK settings the control doesn't expose, set on WebKit's own thread.</summary>
internal static class WebKit
{
    private delegate bool SourceFunc(nint data);
    private static readonly List<SourceFunc> Keep = new();

    [DllImport("libglib-2.0.so.0")] private static extern uint g_idle_add(SourceFunc fn, nint data);
    [DllImport("libwebkit2gtk-4.1.so.0")] private static extern nint webkit_web_view_get_website_data_manager(nint view);
    [DllImport("libwebkit2gtk-4.1.so.0")] private static extern void webkit_website_data_manager_set_tls_errors_policy(nint manager, int policy);

    /// <summary>Self-signed and expired certificates load instead of failing (WEBKIT_TLS_ERRORS_POLICY_IGNORE).</summary>
    public static void IgnoreTlsErrors(NativeWebView web)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (web.TryGetPlatformHandle() is not Avalonia.Platform.IGtkWebViewPlatformHandle gtk || gtk.WebKitWebView == 0) return;
            var view = gtk.WebKitWebView;
            SourceFunc fn = null!;
            fn = _ =>
            {
                try { webkit_website_data_manager_set_tls_errors_policy(webkit_web_view_get_website_data_manager(view), 0); }
                catch (Exception) { }
                lock (Keep) Keep.Remove(fn);
                return false;
            };
            lock (Keep) Keep.Add(fn);
            g_idle_add(fn, 0);
        }
        catch (Exception) { /* another engine, or an older WebKitGTK: certificates are checked as usual */ }
    }
}
