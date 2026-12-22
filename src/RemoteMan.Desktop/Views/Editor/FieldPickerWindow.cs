using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteMan.Desktop.Platform;
using RemoteMan.Protocols.Web;
using RemoteMan.Core.Model;

namespace RemoteMan.Desktop.Views.Editor;

/// <summary>
/// "Pick on page": opens the entry's login page and lets you click the user name box, the password
/// box and the login button in turn. Clicks are caught before the page sees them, so nothing is
/// submitted. What the automatic detection would pick is shown at the top and can be taken as is.
/// </summary>
public sealed class FieldPickerWindow : Window
{
    public sealed record Fields(string User, string Password, string Submit);

    /// <summary>The picker script posts through chrome.webview (WebView2); on WebKitGTK that goes to the bridge's message handler.</summary>
    private const string BridgeShim = """
      (() => {
        if (window.chrome && window.chrome.webview) return;
        window.chrome = window.chrome || {};
        const send = (m) => { try { window.webkit.messageHandlers.postAvWebViewMessage.postMessage(typeof m === 'string' ? m : JSON.stringify(m)); } catch {}
                              try { window.external.invokeCSharpAction(typeof m === 'string' ? m : JSON.stringify(m)); } catch {} };
        window.chrome.webview = { postMessage: send, addEventListener() {}, removeEventListener() {} };
      })();
      """;

    private static readonly string[] Steps = ["Click the user name box", "Click the password box", "Click the login button"];
    private readonly string[] _picked = ["", "", ""];
    private int _step;
    private Fields? _guess;
    private readonly TextBlock _prompt = new() { FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _found = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _status = new() { FontSize = 11, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _useGuess = new() { Content = "Use these", IsVisible = false };
    private readonly Button _skip = new() { Content = "Skip" };
    private readonly Button _back = new() { Content = "Back" };
    private readonly NativeWebView _web = new();
    private readonly string _url;
    private readonly bool _ignoreCert;

    public Fields? Result { get; private set; }

    private FieldPickerWindow(string url, bool ignoreCert)
    {
        _url = url;
        _ignoreCert = ignoreCert;
        Title = "Pick the login fields";
        Width = 1000; Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _found.Foreground = _status.Foreground = AvaloniaThemes.GetBrush("Muted");
        ToolTip.SetTip(_skip, "Leave this one to automatic detection");

        var top = new DockPanel { Margin = new Thickness(14, 10, 14, 10) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        buttons.Children.Add(_useGuess);
        buttons.Children.Add(_back);
        buttons.Children.Add(_skip);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Right);
        top.Children.Add(buttons);
        var texts = new StackPanel();
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(_prompt);
        line.Children.Add(_status);
        texts.Children.Add(line);
        texts.Children.Add(_found);
        top.Children.Add(texts);

        var bar = new Border { Child = top, BorderThickness = new Thickness(0, 0, 0, 1), Background = AvaloniaThemes.GetBrush("Panel"), BorderBrush = AvaloniaThemes.GetBrush("Border") };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_web);
        Content = root;

        _useGuess.Click += (_, _) => { if (_guess is not null) Finish(_guess); };
        _skip.Click += (_, _) => Next("");
        _back.Click += (_, _) => { if (_step > 0) { _step--; _picked[_step] = ""; Update(); } };
        cancel.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        _web.NewWindowRequested += (_, e) => { e.Handled = true; if (e.Request is { } r) _web.Navigate(r); };
        _web.WebMessageReceived += (_, e) => OnMessage(e.Body);
        _web.NavigationCompleted += OnNavigated;
        Opened += (_, _) => Dispatcher.UIThread.Post(Start, DispatcherPriority.Background);
        Update();
    }

    /// <summary>Returns the picked selectors (an empty one means "detect automatically"), or null when cancelled.</summary>
    public static Fields? Pick(Window owner, string url, bool ignoreCertificateErrors)
    {
        var w = new FieldPickerWindow(url, ignoreCertificateErrors);
        Dialogs.RunModal<object?>(w, owner);
        return w.Result;
    }

    private void Start()
    {
        if (_ignoreCert) Sessions.WebKit.IgnoreTlsErrors(_web);
        _status.Text = "Loading…";
        if (Uri.TryCreate(WebSettings.NormalizeUrl(_url), UriKind.Absolute, out var u)) _web.Navigate(u);
        else _status.Text = $"\"{_url}\" isn't an address the browser can open.";
    }

    private async void OnNavigated(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        _status.Text = e.IsSuccess ? "" : "The page didn't load.";
        if (!e.IsSuccess) return;
        try { await _web.InvokeScript(BridgeShim + "\n" + AutoFillScript.PickerScript); }
        catch (Exception) { /* page went away */ }
    }

    private void OnMessage(string? body)
    {
        if (string.IsNullOrEmpty(body)) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            if (r.ValueKind == JsonValueKind.String) { OnMessage(r.GetString()); return; }
            if (r.TryGetProperty("pick", out var pick)) Next(pick.GetString() ?? "");
            else if (r.TryGetProperty("guess", out var g))
            {
                _guess = new Fields(g.GetProperty("user").GetString() ?? "", g.GetProperty("password").GetString() ?? "", g.GetProperty("submit").GetString() ?? "");
                Update();
            }
        }
        catch (Exception) { /* a page posting its own messages */ }
    }

    private void Next(string selector)
    {
        _picked[_step] = selector;
        if (_step == Steps.Length - 1) { Finish(new Fields(_picked[0], _picked[1], _picked[2])); return; }
        _step++;
        Update();
    }

    private void Finish(Fields f)
    {
        Result = f;
        Close();
    }

    private void Update()
    {
        _prompt.Text = $"{_step + 1} of 3: {Steps[_step]}";
        _skip.Content = _step == Steps.Length - 1 ? "Skip and finish" : "Skip";
        _back.IsEnabled = _step > 0;
        var chosen = string.Join("   ", new[] { ("User", 0), ("Password", 1), ("Button", 2) }
            .Where(x => x.Item2 < _step).Select(x => $"{x.Item1}: {(_picked[x.Item2].Length > 0 ? _picked[x.Item2] : "automatic")}"));
        if (_guess is not null)
        {
            _useGuess.IsVisible = true;
            _found.Text = (chosen.Length > 0 ? chosen + "\n" : "") +
                $"Detected: user {Or(_guess.User)}, password {Or(_guess.Password)}, button {Or(_guess.Submit)}. Use these, or click the fields yourself.";
        }
        else _found.Text = chosen.Length > 0 ? chosen : "Clicks on the page are caught here, so nothing is sent to the site.";
    }

    private static string Or(string s) => s.Length > 0 ? s : "(none)";
}
