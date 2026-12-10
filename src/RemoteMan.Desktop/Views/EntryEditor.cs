using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.Core.Model;
using RemoteMan.Core.Security;
using RemoteMan.Core.Storage;

namespace RemoteMan.Desktop.Views;

/// <summary>
/// The entry editor: name, hosts, port or URL, and the login (none, inherited, a saved credential, or typed in).
/// Every other setting of the entry is kept as it is, so an entry edited here loses nothing it got in the
/// Windows editor. The per-protocol pages of the Windows editor follow in a later update.
/// </summary>
public sealed class EntryEditor : Window
{
    private readonly Entry _entry;
    private readonly ISecretProtector _protector;
    private readonly TextBox _name = new(), _hosts = new(), _port = new(), _url = new(), _description = new();
    private readonly TextBox _user = new(), _domain = new(), _password = new() { PasswordChar = '●' };
    private readonly ComboBox _login = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _saved = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _ask = new() { Content = "Ask for the password when connecting" };
    private readonly StackPanel _typed = new() { Spacing = 6 };
    private readonly List<Entry> _credentials;
    private readonly bool _passwordWasSet;

    private static readonly (LoginSource Source, string Label)[] Logins =
    [
        (LoginSource.None, "None (the server asks)"),
        (LoginSource.Inherited, "From the parent folder"),
        (LoginSource.Saved, "A saved credential"),
        (LoginSource.Embedded, "Typed in here"),
    ];

    public EntryEditor(Entry entry, EntryStore store, ISecretProtector protector)
    {
        _entry = entry;
        _protector = protector;
        _credentials = store.Entries.Where(e => e.Kind == EntryKind.Credential).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var isNew = store.Get(entry.Id) is null;
        Title = (isNew ? "New " : "Edit ") + KindLabel(entry.Kind);
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var form = new StackPanel { Spacing = 6 };
        form.Children.Add(new TextBlock { Text = Title, FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        Field(form, "Name", _name);
        _name.Text = entry.Name;

        if (entry.Kind == EntryKind.Web)
        {
            Field(form, "Address", _url);
            _url.Text = entry.Web?.Url ?? "https://";
        }
        else if (entry.HasHosts)
        {
            Field(form, "Host (several separated by commas: the first that answers is used)", _hosts);
            _hosts.Text = string.Join(", ", entry.Endpoints.Select(h => h.Port > 0 ? $"{h.Host}:{h.Port}" : h.Host));
            Field(form, $"Port (empty for {Entry.DefaultPort(entry.Kind)})", _port);
            var ports = entry.Endpoints.Select(h => h.Port).Where(p => p > 0).Distinct().ToList();
            if (ports.Count == 1 && entry.Endpoints.All(h => h.Port == ports[0])) { _port.Text = ports[0].ToString(); _hosts.Text = string.Join(", ", entry.Endpoints.Select(h => h.Host)); }
        }

        var cred = entry.Kind == EntryKind.Credential;
        if (cred || entry.IsConnectable || entry.Kind == EntryKind.Folder)
        {
            if (!cred)
            {
                _login.ItemsSource = Logins.Select(l => l.Label).ToList();
                var at = Array.FindIndex(Logins, l => l.Source == entry.Login);
                _login.SelectedIndex = at < 0 ? 0 : at;
                Field(form, "Login", _login);
                _saved.ItemsSource = _credentials.Select(c => c.Name).ToList();
                _saved.SelectedIndex = _credentials.FindIndex(c => c.Id == entry.CredentialId);
                form.Children.Add(_saved);
            }
            Field(_typed, "User name", _user);
            Field(_typed, "Domain", _domain);
            Field(_typed, "Password", _password);
            _typed.Children.Add(_ask);
            form.Children.Add(_typed);
            var c = entry.Credential;
            _user.Text = c?.UserName;
            _domain.Text = c?.Domain;
            _ask.IsChecked = c?.AskPassword == true;
            _passwordWasSet = !string.IsNullOrEmpty(c?.ProtectedPassword);
            _password.PlaceholderText = _passwordWasSet ? "Saved (type to change)" : "";
            _login.SelectionChanged += (_, _) => ShowLogin();
            ShowLogin();
        }

        Field(form, "Description", _description);
        _description.Text = entry.Description;

        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        var save = new Button { Content = "Save", MinWidth = 80, IsDefault = true };
        save.Classes.Add("accent");
        cancel.Click += (_, _) => Close(false);
        save.Click += (_, _) => { if (Apply()) Close(true); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        form.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(20, 18, 20, 16), Child = form };
        Opened += (_, _) => { _name.Focus(); _name.SelectAll(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
    }

    private static string KindLabel(EntryKind k) => k switch
    {
        EntryKind.Folder => "folder",
        EntryKind.Credential => "credential",
        EntryKind.Rdp => "RDP entry",
        EntryKind.Ssh => "SSH entry",
        EntryKind.Vnc => "VNC entry",
        EntryKind.Web => "web entry",
        _ => k + " entry",
    };

    private static void Field(Panel parent, string label, Control input)
    {
        parent.Children.Add(new TextBlock { Text = label, Classes = { "muted" }, Margin = new Thickness(0, 4, 0, 0) });
        parent.Children.Add(input);
    }

    private LoginSource SelectedLogin => _entry.Kind == EntryKind.Credential ? LoginSource.Embedded
        : _login.SelectedIndex >= 0 ? Logins[_login.SelectedIndex].Source : LoginSource.None;

    private void ShowLogin()
    {
        _saved.IsVisible = SelectedLogin == LoginSource.Saved;
        _typed.IsVisible = SelectedLogin == LoginSource.Embedded;
    }

    private bool Apply()
    {
        var name = (_name.Text ?? "").Trim();
        if (name.Length == 0) { _name.Focus(); return false; }
        _entry.Name = name;
        _entry.Description = string.IsNullOrWhiteSpace(_description.Text) ? null : _description.Text.Trim();
        if (_entry.Kind == EntryKind.Web)
        {
            _entry.Web ??= new WebSettings();
            _entry.Web.Url = WebSettings.NormalizeUrl(_url.Text);
        }
        else if (_entry.HasHosts)
        {
            int.TryParse(_port.Text, out var port);
            _entry.Endpoints = (_hosts.Text ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Select(h =>
                {
                    var i = h.LastIndexOf(':');
                    // host:port, but not a bare IPv6 address.
                    if (i > 0 && h.IndexOf(':') == i && int.TryParse(h[(i + 1)..], out var p)) return new HostEndpoint(h[..i], p);
                    return new HostEndpoint(h, port);
                }).ToList();
        }
        if (_entry.Kind == EntryKind.Credential || _entry.IsConnectable || _entry.Kind == EntryKind.Folder)
        {
            var login = SelectedLogin;
            if (_entry.Kind != EntryKind.Credential) _entry.Login = login;
            if (login == LoginSource.Saved)
                _entry.CredentialId = _saved.SelectedIndex >= 0 ? _credentials[_saved.SelectedIndex].Id : null;
            if (login == LoginSource.Embedded)
            {
                var c = _entry.Credential ??= new CredentialData();
                c.UserName = string.IsNullOrWhiteSpace(_user.Text) ? null : _user.Text.Trim();
                c.Domain = string.IsNullOrWhiteSpace(_domain.Text) ? null : _domain.Text.Trim();
                c.AskPassword = _ask.IsChecked == true;
                if (!string.IsNullOrEmpty(_password.Text)) c.ProtectedPassword = _protector.Protect(_password.Text);
                if (c.AskPassword) c.ProtectedPassword = null;
            }
        }
        return true;
    }
}
