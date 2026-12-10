using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using RemoteMan.App.Services;
using RemoteMan.Core.Storage;
using RemoteMan.Data;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Settings;

/// <summary>
/// ☰ > Data sources: the list of data sources (local file, PostgreSQL, SQL Server, MySQL, account workspaces),
/// each one's servers, vault passphrase and gateway, and for PostgreSQL the Users tab where admins manage the
/// team's database logins. Same as on Windows.
/// </summary>
public sealed class DataSourceWindow : Window
{
    private readonly AppSettings _settings;
    private DataSourceConfig? _current;
    private static readonly FontFamily Mono = new("Cascadia Mono, DejaVu Sans Mono, Liberation Mono, monospace");

    private static readonly Dictionary<DataSourceKind, string> Hints = new()
    {
        [DataSourceKind.Sqlite] = "Local file, one path per line. Default and fastest for a single user.",
        [DataSourceKind.PostgreSql] = "Recommended for teams: changes reach other users instantly (LISTEN/NOTIFY). A primary and standby pair: one line per server, or Host=pg1,pg2 (RemoteMan always uses whichever is primary). deploy/postgres sets up such a pair on Debian; admins then manage the team's logins on the Users tab.\nHost=pg1;Database=remoteman;Username=remoteman;Password=…",
        [DataSourceKind.SqlServer] = "Changes show within about half a second. Use an Always On listener with MultiSubnetFailover=True, or list a second server.\nServer=sql1;Database=RemoteMan;User ID=remoteman;Password=…;TrustServerCertificate=True",
        [DataSourceKind.MySql] = "MySQL or MariaDB. Changes show within about half a second.\nServer=db1;Database=remoteman;User ID=remoteman;Password=…",
    };

    // list side
    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly Button _remove = new() { Content = "Remove", Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _accountText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly Button _accountButton = new() { Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };

    // connection tab
    private readonly RadioButton _connectionTab = new() { Content = "Connection", GroupName = "dsTab", IsChecked = true };
    private readonly RadioButton _usersTab = new() { Content = "Users", GroupName = "dsTab" };
    private readonly Control _connectionPanel;
    private readonly Border _hostedPanel = new() { IsVisible = false, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 10), Margin = new Thickness(0, 0, 0, 10) };
    private readonly TextBlock _hostedTitle = new() { FontSize = 14, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _hostedText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly Grid _connectionGrid = new() { ColumnDefinitions = new ColumnDefinitions("130,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto") };
    private readonly TextBox _name = new() { Margin = new Thickness(0, 2) };
    private readonly ComboBox _kind = new() { Width = 200, Margin = new Thickness(0, 2) };
    private readonly TextBox _conn = new() { Height = 110, Margin = new Thickness(0, 2), AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = Mono, FontSize = 11, VerticalContentAlignment = VerticalAlignment.Top };
    private readonly TextBox _vault = new() { Margin = new Thickness(0, 2), PasswordChar = '●' };
    private readonly CheckBox _sso = new() { Content = "Use my login (Kerberos SSO)", Margin = new Thickness(0, 6, 0, 2) };
    private readonly TextBox _gateway = new() { Width = 140 };
    private readonly CheckBox _gatewayAlways = new() { Content = "Always (skip the direct try)", Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(130, 8, 0, 0), FontSize = 11 };
    private readonly TextBlock _testResult = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    // users tab
    private const string UpdateCommand = "sudo bash remoteman-db.sh update";
    private enum MessageAction { None, Retry, CopyUpdateCommand, ChangeMyPassword }
    private readonly DockPanel _usersPanel = new() { Margin = new Thickness(12, 10), IsVisible = false };
    private readonly TextBlock _signedInText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _signedInPill = new() { Margin = new Thickness(8, 0, 0, 0), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly TextBlock _signedInPillText = new() { FontSize = 11 };
    private readonly StackPanel _serverDots = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly DockPanel _adminView = new() { IsVisible = false };
    private readonly ListBox _loginList = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly Button _resetButton = new() { Content = "Reset password…", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _accessButton = new() { Content = "Change access ▾", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _enableButton = new() { Content = "Disable", Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _removeLoginButton = new() { Content = "Remove", Margin = new Thickness(6, 0, 0, 0) };
    private readonly StackPanel _messageView = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 440 };
    private readonly TextBlock _messageTitle = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _messageText = new() { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox _messageCode = new() { IsReadOnly = true, FontFamily = Mono, FontSize = 11, Margin = new Thickness(0, 10, 0, 0), IsVisible = false };
    private readonly Button _messageButton = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0), MinWidth = 120, IsVisible = false };
    private PostgresLogins? _logins;
    private DbLoginSelf? _self;
    private MessageAction _messageAction;
    private int _usersLoad;

    public DataSourceWindow() : this(new AppSettings()) { }

    public DataSourceWindow(AppSettings settings)
    {
        _settings = settings;
        Title = "Data sources";
        Width = 860; Height = 560; MinWidth = 720; MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var muted = AvaloniaThemes.GetBrush("Muted");
        var border = AvaloniaThemes.GetBrush("Border");

        // footer
        var test = new Button { Content = "Test", MinWidth = 76 };
        var use = new Button { Content = "Use and close", MinWidth = 96, Margin = new Thickness(6, 0, 0, 0) };
        use.Classes.Add("accent");
        var cancel = new Button { Content = "Cancel", MinWidth = 76, Margin = new Thickness(6, 0, 0, 0) };
        test.Click += async (_, _) => await TestAsync();
        use.Click += (_, _) => Use();
        cancel.Click += (_, _) => Close(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(test); buttons.Children.Add(use); buttons.Children.Add(cancel);
        _testResult.Foreground = AvaloniaThemes.GetBrush("Presence");
        var footRow = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        footRow.Children.Add(buttons); footRow.Children.Add(_testResult);
        var footer = new Border { Background = AvaloniaThemes.GetBrush("Header"), BorderBrush = border, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8), Child = footRow };
        DockPanel.SetDock(footer, Dock.Bottom);

        // left: list, account, add/remove
        var add = new Button { Content = "Add" };
        add.Click += (_, _) => Add();
        _remove.Click += (_, _) => Remove();
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6) };
        addRow.Children.Add(add); addRow.Children.Add(_remove);
        _accountText.Foreground = muted;
        _accountButton.Click += async (_, _) => await AccountAsync();
        var accountStack = new StackPanel();
        accountStack.Children.Add(_accountText); accountStack.Children.Add(_accountButton);
        var account = new Border { BorderBrush = border, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(8, 8, 8, 2), Child = accountStack };
        _list.ItemTemplate = new FuncDataTemplate<DataSourceConfig>((d, _) =>
        {
            var s = new StackPanel { Margin = new Thickness(0, 2) };
            s.Children.Add(new TextBlock { Text = d?.Name });
            if (d?.Hosted is { } h) s.Children.Add(new TextBlock { Text = "RemoteMan · " + h.AccessLabel, FontSize = 10.5, Foreground = AvaloniaThemes.GetBrush("Faint") });
            return s;
        }, false);
        _list.SelectionChanged += (_, _) => OnSelect();
        var left = new DockPanel { Background = AvaloniaThemes.GetBrush("Panel") };
        DockPanel.SetDock(addRow, Dock.Bottom); DockPanel.SetDock(account, Dock.Bottom);
        left.Children.Add(addRow); left.Children.Add(account); left.Children.Add(_list);

        // right: tabs
        foreach (var t in new[] { _connectionTab, _usersTab }) { t.Classes.Add("tab"); t.Height = 26; t.Padding = new Thickness(12, 0); }
        ToolTip.SetTip(_usersTab, "Database logins for your team (PostgreSQL, admins only)");
        _connectionTab.IsCheckedChanged += (_, _) => OnTabChanged();
        _usersTab.IsCheckedChanged += (_, _) => OnTabChanged();
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        tabs.Children.Add(_connectionTab); tabs.Children.Add(_usersTab);
        var tabBar = new Border { BorderBrush = border, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 6, 10, 0), Child = tabs };
        DockPanel.SetDock(tabBar, Dock.Top);

        // connection page
        _hostedPanel.BorderBrush = border;
        _hostedPanel.Background = AvaloniaThemes.GetBrush("Panel");
        _hostedText.Foreground = muted;
        var hostedStack = new StackPanel();
        hostedStack.Children.Add(_hostedTitle); hostedStack.Children.Add(_hostedText);
        _hostedPanel.Child = hostedStack;
        TextBlock L(string t, bool top = false) => new() { Text = t, Foreground = muted, VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Center, Margin = new Thickness(0, top ? 6 : 0, 0, 0) };
        void G(Control c, int row, int col) { Grid.SetRow(c, row); Grid.SetColumn(c, col); _connectionGrid.Children.Add(c); }
        _kind.ItemsSource = Enum.GetValues<DataSourceKind>();
        _kind.HorizontalAlignment = HorizontalAlignment.Left;
        _kind.SelectionChanged += (_, _) => { if (_kind.SelectedItem is DataSourceKind k) { _hint.Text = Hints[k]; _sso.IsVisible = _current?.Hosted is null && k != DataSourceKind.Sqlite; } };
        ToolTip.SetTip(_vault, "Shared by everyone on this data source; encrypts passwords and keys");
        ToolTip.SetTip(_sso, "Sign in to the database with your Kerberos ticket (kinit). User and password in the server lines are ignored.");
        ToolTip.SetTip(_gateway, "A site on your RemoteMan gateway relay (☰ > Integrations > Gateway settings). Empty = the relay's only site when it has just one. The database is tried directly first either way.");
        ToolTip.SetTip(_gatewayAlways, "Off: each connection tries the servers directly first and uses the gateway only when they don't answer (off-site).");
        var gwRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 2) };
        gwRow.Children.Add(_gateway); gwRow.Children.Add(_gatewayAlways);
        G(L("Name"), 0, 0); G(_name, 0, 1);
        G(L("Type"), 1, 0); G(_kind, 1, 1);
        G(L("Servers", true), 2, 0); G(_conn, 2, 1);
        G(L("Vault passphrase"), 3, 0); G(_vault, 3, 1);
        G(_sso, 4, 1);
        G(L("Gateway site"), 5, 0); G(gwRow, 5, 1);
        _hint.Foreground = muted;
        var connStack = new StackPanel { Margin = new Thickness(12, 10) };
        connStack.Children.Add(_hostedPanel); connStack.Children.Add(_connectionGrid); connStack.Children.Add(_hint);
        _connectionPanel = new ScrollViewer { Content = connStack };

        BuildUsersPanel();
        var pages = new Grid();
        pages.Children.Add(_connectionPanel);
        pages.Children.Add(_usersPanel);
        var right = new DockPanel();
        right.Children.Add(tabBar);
        right.Children.Add(pages);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("190,*") };
        Grid.SetColumn(right, 1);
        body.Children.Add(left); body.Children.Add(right);
        var root = new DockPanel();
        root.Children.Add(footer);
        root.Children.Add(body);
        Content = root;

        _list.ItemsSource = _settings.DataSources.ToList();
        _list.SelectedItem = _settings.Active;
        ShowAccount();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(false); };
    }

    private void RefreshList(DataSourceConfig? select)
    {
        _current = null;
        _list.ItemsSource = _settings.DataSources.ToList();
        _list.SelectedItem = select;
    }

    private void ShowAccount()
    {
        var acc = HostedAccount.Instance;
        _accountText.Text = acc.IsSignedIn
            ? $"RemoteMan account: {acc.Account}{(acc.Problem is { } p ? $"\n{p}" : "")}"
            : "Have a RemoteMan account? Sign in and your workspaces show up here.";
        _accountButton.Content = acc.IsSignedIn ? "Account…" : "Sign in…";
    }

    private async Task AccountAsync()
    {
        Commit();
        var selected = _current;
        _current = null;
        if (await AccountDialog.ShowAsync(this, _settings))
            RefreshList(selected is not null && _settings.DataSources.Contains(selected) ? selected
                : _settings.DataSources.LastOrDefault(d => d.Hosted is not null) ?? _settings.Active);
        else _current = selected;
        ShowAccount();
    }

    private void OnSelect()
    {
        Commit();
        _current = _list.SelectedItem as DataSourceConfig;
        if (_current is null) return;
        ShowHosted(_current);
        _name.Text = _current.Name;
        _kind.SelectedItem = _current.Kind;
        _conn.Text = string.Join("\n", _current.ConnectionStrings);
        _vault.Text = Secrets.LoadVaultPassphrase(_current) ?? "";
        _sso.IsChecked = _current.UseWindowsLogin;
        _gateway.Text = _current.GatewaySite ?? "";
        _gatewayAlways.IsChecked = _current.GatewayAlways;
        if (_usersTab.IsChecked == true) _ = LoadUsersAsync();
    }

    private void ShowHosted(DataSourceConfig cfg)
    {
        var h = cfg.Hosted;
        _hostedPanel.IsVisible = h is not null;
        foreach (var c in _connectionGrid.Children)
            if (Grid.GetRow(c) is 0 or 1 or 2 or 4) c.IsVisible = h is null;
        _sso.IsVisible = h is null && cfg.Kind != DataSourceKind.Sqlite;
        _hint.IsVisible = h is null;
        _usersTab.IsVisible = h is null;
        if (h is not null && _usersTab.IsChecked == true) _connectionTab.IsChecked = true;
        _remove.IsEnabled = h is null;
        ToolTip.SetTip(_remove, h is null ? null : "A workspace from your RemoteMan account. It goes when the admin takes you out of it, or when you sign out.");
        if (h is null) return;
        _hostedTitle.Text = cfg.Name;
        var server = Uri.TryCreate(h.Server, UriKind.Absolute, out var u) ? u.Host : h.Server;
        _hostedText.Text = $"{(h.Description is { Length: > 0 } d ? d + "\n" : "")}A workspace on {server}, from your RemoteMan account {h.Account}. " +
            $"Your access: {h.AccessLabel}.{(cfg.RuntimePassword is null ? " Sign in to open it." : "")}\n\n" +
            "Members and access are managed on the RemoteMan website. The vault passphrase below is shared by everyone in the workspace: " +
            "ask whoever runs it, or choose it if you're the first one in.";
    }

    private void Commit()
    {
        if (_current is null) return;
        var gw = (_gateway.Text ?? "").Trim();
        var vault = _vault.Text ?? "";
        if (_current.Hosted is not null)
        {
            _current.GatewaySite = gw.Length == 0 ? null : gw;
            _current.GatewayAlways = _current.GatewaySite is not null && _gatewayAlways.IsChecked == true;
            if (vault.Length > 0) Secrets.SaveVaultPassphrase(_current, vault);
            return;
        }
        _current.Name = (_name.Text ?? "").Trim();
        _current.Kind = (DataSourceKind)(_kind.SelectedItem ?? DataSourceKind.Sqlite);
        _current.ConnectionStrings = (_conn.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        _current.UseWindowsLogin = _sso.IsChecked == true && _current.Kind != DataSourceKind.Sqlite;
        _current.GatewaySite = _current.Kind == DataSourceKind.Sqlite || gw.Length == 0 ? null : gw;
        _current.GatewayAlways = _current.GatewaySite is not null && _gatewayAlways.IsChecked == true;
        _current.UseSharedVaultKey = _current.Kind != DataSourceKind.Sqlite || vault.Length > 0;
        if (vault.Length > 0) Secrets.SaveVaultPassphrase(_current, vault);
    }

    private void Add()
    {
        Commit();
        var d = new DataSourceConfig { Name = "Team", Kind = DataSourceKind.PostgreSql };
        _settings.DataSources.Add(d);
        RefreshList(d);
    }

    private void Remove()
    {
        if (_current is null || _current.Hosted is not null || _settings.DataSources.Count <= 1) return;
        _settings.DataSources.Remove(_current);
        RefreshList(_settings.DataSources[0]);
    }

    private async Task TestAsync()
    {
        Commit();
        if (_current is null) return;
        _testResult.Text = "Testing…";
        try
        {
            await using var src = DataSourceFactory.Create(_current, GatewayService.Instance.RouteFor(_current));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await src.InitializeAsync();
            var n = (await src.LoadAllAsync()).Count;
            _testResult.Text = $"OK: {n} entries, {sw.ElapsedMilliseconds} ms";
        }
        catch (Exception ex) { _testResult.Text = ex.GetBaseException().Message; }
    }

    private void Use()
    {
        Commit();
        if (_current is null) return;
        if (_current.Kind != DataSourceKind.Sqlite && Secrets.LoadVaultPassphrase(_current) is null)
        {
            _testResult.Text = "Set a vault passphrase for a shared data source.";
            return;
        }
        _settings.ActiveDataSource = _current.Name;
        _settings.Save();
        Close(true);
    }

    // ================= Users tab =================

    private sealed class LoginRow
    {
        public required DbLogin Login { get; init; }
        public required bool IsMe { get; init; }
        public string Name => Login.Name;
        public string Initials => Login.Name.Length <= 2 ? Login.Name.ToUpperInvariant() : Login.Name[..2].ToUpperInvariant();
        public string Note => IsMe ? "you" : Login.Access == DbLoginAccess.Shared ? "default login" : "";
    }

    private static string AccessText(DbLoginAccess a) => a switch
    {
        DbLoginAccess.Shared => "Shared admin",
        DbLoginAccess.Admin => "Admin",
        DbLoginAccess.Edit => "Can edit",
        _ => "Read only",
    };

    private static IBrush AccessColor(DbLoginAccess a) => a switch
    {
        DbLoginAccess.Shared => AvaloniaThemes.GetBrush("Warn"),
        DbLoginAccess.Admin => new SolidColorBrush(Color.FromRgb(0xB4, 0x9C, 0xF0)),
        DbLoginAccess.Edit => AvaloniaThemes.GetBrush("Link"),
        _ => AvaloniaThemes.GetBrush("Muted"),
    };

    private static readonly ColumnDefinitions LoginColumns = new("30,*,110,90,120");

    private void BuildUsersPanel()
    {
        var muted = AvaloniaThemes.GetBrush("Muted");
        var faint = AvaloniaThemes.GetBrush("Faint");
        var border = AvaloniaThemes.GetBrush("Border");
        _signedInText.Foreground = muted;
        _signedInPill.Child = _signedInPillText;
        var who = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(_signedInText); who.Children.Add(_signedInPill);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(_serverDots, Dock.Right);
        top.Children.Add(_serverDots); top.Children.Add(who);
        DockPanel.SetDock(top, Dock.Top);
        _usersPanel.Children.Add(top);

        // admin view
        var note = new TextBlock
        {
            Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
            Text = "Logins live in the database, so the standby gets every change by itself. Removing a login closes their open connections; their name stays on what they changed.",
        };
        var addLogin = new Button { Content = "Add login…", MinWidth = 90 };
        addLogin.Classes.Add("accent");
        addLogin.Click += async (_, _) => await AddLoginAsync();
        _resetButton.Click += async (_, _) => await ResetPasswordAsync();
        _accessButton.Click += (_, _) => ShowAccessMenu();
        _enableButton.Click += async (_, _) => await ToggleEnabledAsync();
        _removeLoginButton.Foreground = AvaloniaThemes.GetBrush("Bad");
        _removeLoginButton.Click += async (_, _) => await RemoveLoginAsync();
        var refresh = new Button { Content = "Refresh", Margin = new Thickness(18, 0, 0, 0) };
        refresh.Click += async (_, _) => await LoadUsersAsync();
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var b in new Control[] { addLogin, _resetButton, _accessButton, _enableButton, _removeLoginButton, refresh }) actions.Children.Add(b);
        DockPanel.SetDock(note, Dock.Bottom); DockPanel.SetDock(actions, Dock.Bottom);
        _adminView.Children.Add(note);
        _adminView.Children.Add(actions);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("30,*,110,90,120") };
        void H(string t, int col) { var tb = new TextBlock { Text = t, Foreground = faint, FontSize = 11 }; Grid.SetColumn(tb, col); header.Children.Add(tb); }
        H("LOGIN", 1); H("ACCESS", 2); H("ONLINE", 3); H("LAST CHANGE", 4);
        var headerBar = new Border { Background = AvaloniaThemes.GetBrush("Panel"), BorderBrush = AvaloniaThemes.GetBrush("BorderSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 4), Child = header };
        DockPanel.SetDock(headerBar, Dock.Top);
        _loginList.ItemTemplate = new FuncDataTemplate<LoginRow>((r, _) => r is null ? new Panel() : LoginRowView(r), false);
        _loginList.SelectionChanged += (_, _) => UpdateLoginButtons();
        _loginList.DoubleTapped += async (_, _) => { if (Selected is not null) await ResetPasswordAsync(); };
        var table = new DockPanel();
        table.Children.Add(headerBar); table.Children.Add(_loginList);
        _adminView.Children.Add(new Border { BorderBrush = border, BorderThickness = new Thickness(1), Background = AvaloniaThemes.GetBrush("Work"), Child = table });

        // message view
        _messageTitle.Foreground = AvaloniaThemes.GetBrush("TextStrong");
        _messageText.Foreground = muted;
        _messageButton.Click += (_, _) => OnMessageButton();
        _messageView.Children.Add(_messageTitle);
        _messageView.Children.Add(_messageText);
        _messageView.Children.Add(_messageCode);
        _messageView.Children.Add(_messageButton);

        var body = new Grid();
        body.Children.Add(_adminView);
        body.Children.Add(_messageView);
        _usersPanel.Children.Add(body);
    }

    private static Control LoginRowView(LoginRow r)
    {
        var l = r.Login;
        var g = new Grid { Height = 26, ColumnDefinitions = new ColumnDefinitions("30,*,110,90,120") };
        var avatar = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Background = l.CanLogin ? new SolidColorBrush(Color.Parse(RemoteMan.App.ViewModels.PresenceChip.ColorFor(l.Name))) : AvaloniaThemes.GetBrush("FolderIcon"),
            Child = new TextBlock { Text = r.Initials, FontSize = 8.5, FontWeight = FontWeight.Bold, Foreground = AvaloniaThemes.GetBrush("Bg"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        g.Children.Add(avatar);
        var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock { Text = r.Name, Foreground = AvaloniaThemes.GetBrush(l.CanLogin ? "TextStrong" : "Faint") });
        name.Children.Add(new TextBlock { Text = r.Note, Margin = new Thickness(6, 0, 0, 0), FontSize = 11, Foreground = AvaloniaThemes.GetBrush("Faint") });
        Grid.SetColumn(name, 1); g.Children.Add(name);
        var accessBrush = l.CanLogin ? AccessColor(l.Access) : AvaloniaThemes.GetBrush("Faint");
        var access = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 0), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, BorderBrush = accessBrush,
            Child = new TextBlock { Text = l.CanLogin ? AccessText(l.Access) : "Disabled", FontSize = 11, Foreground = accessBrush },
        };
        Grid.SetColumn(access, 2); g.Children.Add(access);
        var online = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        online.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Fill = AvaloniaThemes.GetBrush(l.Connections > 0 ? "Ok" : "Faint"), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        online.Children.Add(new TextBlock { Text = l.Connections > 0 ? (l.Connections == 1 ? "yes" : $"yes ({l.Connections})") : "no", Foreground = AvaloniaThemes.GetBrush("Muted") });
        Grid.SetColumn(online, 3); g.Children.Add(online);
        var last = new TextBlock { Text = l.LastChange is { } at ? at.ToLocalTime().ToString("dd MMM HH:mm") : "never", Foreground = AvaloniaThemes.GetBrush("Muted"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(last, 4); g.Children.Add(last);
        return g;
    }

    private void OnTabChanged()
    {
        var users = _usersTab.IsChecked == true;
        _connectionPanel.IsVisible = !users;
        _usersPanel.IsVisible = users;
        if (users) _ = LoadUsersAsync();
    }

    private static string? AdminConnectionString(DataSourceConfig cfg)
    {
        var lines = cfg.ConnectionStrings.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (lines.Count == 0) return null;
        var cs = DataSourceFactory.PostgresPair(lines);
        return cfg.UseWindowsLogin ? DataSourceFactory.WithWindowsLogin(DataSourceKind.PostgreSql, cs) : cs;
    }

    private async Task LoadUsersAsync(string? selectName = null)
    {
        Commit();
        var load = ++_usersLoad;
        _logins = null;
        _self = null;
        _serverDots.Children.Clear();
        _signedInText.Text = "";
        _signedInPill.IsVisible = false;

        if (_current is null) { ShowMessage("No data source selected", ""); return; }
        if (_current.Kind != DataSourceKind.PostgreSql)
        {
            ShowMessage("Logins are managed on the server",
                _current.Kind == DataSourceKind.Sqlite
                    ? "A local file has no logins. The Users tab is for shared PostgreSQL data sources."
                    : "For MySQL and SQL Server, create and remove logins on the database server. The Users tab works with PostgreSQL data sources set up with remoteman-db.");
            return;
        }
        string? cs;
        try { cs = AdminConnectionString(_current); }
        catch (Exception ex) { ShowMessage("The connection string isn't valid", ex.GetBaseException().Message); return; }
        if (cs is null) { ShowMessage("No servers yet", "Fill in the servers on the Connection tab first."); return; }

        ShowMessage("Loading logins…", "");
        var logins = new PostgresLogins(cs);
        try
        {
            var self = await logins.GetSelfAsync();
            if (load != _usersLoad) return;
            if (self is null || self.Version < PostgresLogins.RequiredVersion)
            {
                ShowMessage("The servers need a one-time update",
                    "Copy the new remoteman-db.sh (in RemoteMan's deploy/postgres folder) to both servers and run this on each, then press Refresh.",
                    UpdateCommand, "Copy command", MessageAction.CopyUpdateCommand);
                return;
            }
            _logins = logins;
            _self = self;
            _signedInText.Text = $"Signed in as {self.Login}";
            if (self.Access is { } access)
            {
                _signedInPillText.Text = AccessText(access);
                _signedInPillText.Foreground = _signedInPill.BorderBrush = AccessColor(access);
                _signedInPill.IsVisible = true;
            }
            if (!self.IsAdmin)
            {
                ShowMessage("Only admins manage logins",
                    "You can change your own password here. Ask an admin for a new login or different access.",
                    button: "Change my password…", action: MessageAction.ChangeMyPassword);
                return;
            }

            var list = await logins.ListAsync();
            IReadOnlyList<DbServerState> servers = [];
            try { servers = await logins.ServersAsync(); } catch (DbLoginException) { }
            if (load != _usersLoad) return;

            var rows = list.Select(l => new LoginRow { Login = l, IsMe = l.Name == self.Login }).ToList();
            _loginList.ItemsSource = rows;
            _usersTab.Content = $"Users  {rows.Count}";
            _loginList.SelectedItem = rows.FirstOrDefault(r => r.Name == selectName) ?? rows.FirstOrDefault(r => !r.IsMe && r.Login.Access != DbLoginAccess.Shared) ?? rows.FirstOrDefault();
            ShowServers(servers);
            _messageView.IsVisible = false;
            _adminView.IsVisible = true;
            UpdateLoginButtons();
        }
        catch (DbLoginException ex)
        {
            if (load != _usersLoad) return;
            ShowMessage("Can't reach the database", ex.Message, button: "Try again", action: MessageAction.Retry);
        }
    }

    private void ShowServers(IReadOnlyList<DbServerState> servers)
    {
        _serverDots.Children.Clear();
        foreach (var s in servers)
        {
            var text = s.Role == "primary" ? $"{s.Address} primary"
                : s.InSync ? $"{s.Address} standby, in sync"
                : s.State == "streaming" ? $"{s.Address} standby, {s.LagBytes / (1024 * 1024)} MB behind"
                : $"{s.Address} standby, {s.State}";
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };
            item.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Fill = AvaloniaThemes.GetBrush(s.InSync ? "Ok" : "Warn") });
            item.Children.Add(new TextBlock { Text = text, FontSize = 11, Foreground = AvaloniaThemes.GetBrush("Muted"), VerticalAlignment = VerticalAlignment.Center });
            _serverDots.Children.Add(item);
        }
        if (servers.Count == 1)
            _serverDots.Children.Add(new TextBlock { Text = "no standby connected", FontSize = 11, Foreground = AvaloniaThemes.GetBrush("Faint"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
    }

    private void ShowMessage(string title, string text, string? code = null, string? button = null, MessageAction action = MessageAction.None)
    {
        _adminView.IsVisible = false;
        _messageView.IsVisible = true;
        _messageTitle.Text = title;
        _messageText.Text = text;
        _messageText.IsVisible = !string.IsNullOrEmpty(text);
        _messageCode.Text = code ?? "";
        _messageCode.IsVisible = code is not null;
        _messageButton.Content = button;
        _messageButton.IsVisible = button is not null;
        _messageAction = action;
        if (action == MessageAction.None) _usersTab.Content = "Users";
    }

    private async void OnMessageButton()
    {
        switch (_messageAction)
        {
            case MessageAction.Retry: await LoadUsersAsync(); break;
            case MessageAction.CopyUpdateCommand:
                if (await CopyAsync(UpdateCommand)) _messageButton.Content = "Copied";
                break;
            case MessageAction.ChangeMyPassword: await ChangeMyPasswordAsync(); break;
        }
    }

    private LoginRow? Selected => _loginList.SelectedItem as LoginRow;

    private void UpdateLoginButtons()
    {
        var row = Selected;
        var isShared = row?.Login.Access == DbLoginAccess.Shared;
        var isMe = row?.IsMe == true;
        _resetButton.IsEnabled = row is not null;
        _accessButton.IsEnabled = row is not null && !isShared && !isMe;
        _enableButton.IsEnabled = row is not null && (!isMe || row.Login.CanLogin == false);
        _enableButton.Content = row is { Login.CanLogin: false } ? "Enable" : "Disable";
        _removeLoginButton.IsEnabled = row is not null && !isShared && !isMe;
        ToolTip.SetTip(_accessButton, isShared ? "The shared login always has full access." : isMe ? "Ask another admin to change your own access." : null);
    }

    private async Task AddLoginAsync()
    {
        if (_logins is null) return;
        var name = new TextBox { MinWidth = 260 };
        var password = new TextBox { MinWidth = 200, FontFamily = Mono, Text = PostgresLogins.GeneratePassword() };
        var access = AccessPicker(DbLoginAccess.Edit);
        var error = ErrorLine();
        var body = new StackPanel { Width = 440 };
        body.Children.Add(FormGrid(("Login name", name), ("Password", WithGenerate(password)), ("Access", access.Panel)));
        body.Children.Add(Small("Lowercase letters, digits and _ only. The password is shown once more on the next step, with their connection string."));
        body.Children.Add(error);
        name.AttachedToVisualTree += (_, _) => name.Focus();

        while (true)
        {
            if (Dialogs.Choose("Add login", "", ["Add", "Cancel"], this, body) != 0) return;
            var n = (name.Text ?? "").Trim();
            var pw = password.Text ?? "";
            string? problem = !PostgresLogins.IsValidName(n) ? "Login names: lowercase letters, digits and _ only, starting with a letter or _."
                : pw.Length < 8 ? "The password must be at least 8 characters." : null;
            if (problem is null)
            {
                try
                {
                    await _logins.AddAsync(n, pw, access.Selected);
                    ShowConnectionString($"Added {n} ({AccessText(access.Selected).ToLowerInvariant()})", n, pw);
                    await LoadUsersAsync(selectName: n);
                    return;
                }
                catch (DbLoginException ex) { problem = ex.Message; }
            }
            error.Text = problem;
            error.IsVisible = true;
        }
    }

    private async Task ResetPasswordAsync()
    {
        if (_logins is null || Selected is not { } row) return;
        var password = new TextBox { MinWidth = 200, FontFamily = Mono, Text = PostgresLogins.GeneratePassword() };
        var error = ErrorLine();
        var body = new StackPanel { Width = 440 };
        body.Children.Add(FormGrid(("New password", WithGenerate(password))));
        var note = row.IsMe
            ? "This is the login you're signed in with. RemoteMan updates the password in this data source for you."
            : row.Login.Connections > 0
                ? $"{row.Name} is connected right now. The open session keeps working until RemoteMan restarts, then {row.Name} needs the new connection string."
                : row.Login.CanLogin ? "" : $"{row.Name} is disabled. A new password turns the login back on.";
        if (note.Length > 0) body.Children.Add(Small(note));
        body.Children.Add(error);

        while (true)
        {
            if (Dialogs.Choose($"Reset password for {row.Name}", "", ["Reset", "Cancel"], this, body) != 0) return;
            var pw = password.Text ?? "";
            string? problem = pw.Length < 8 ? "The password must be at least 8 characters." : null;
            if (problem is null)
            {
                try
                {
                    await _logins.SetPasswordAsync(row.Name, pw);
                    if (row.IsMe) UseNewOwnPassword(row.Name, pw);
                    else ShowConnectionString($"New password for {row.Name}", row.Name, pw);
                    await LoadUsersAsync(selectName: row.Name);
                    return;
                }
                catch (DbLoginException ex) { problem = ex.Message; }
            }
            error.Text = problem;
            error.IsVisible = true;
        }
    }

    private void ShowAccessMenu()
    {
        if (Selected is not { } row) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var (access, tip) in new[]
                 {
                     (DbLoginAccess.ReadOnly, "Sees everything and connects, can't change entries"),
                     (DbLoginAccess.Edit, "Adds and changes entries, folders and credentials"),
                     (DbLoginAccess.Admin, "Can edit, and manages logins"),
                 })
        {
            var item = new MenuItem { Header = AccessText(access), ToggleType = MenuItemToggleType.CheckBox, IsChecked = access == row.Login.Access };
            ToolTip.SetTip(item, tip);
            item.Click += async (_, _) => await SetAccessAsync(row, access);
            menu.Items.Add(item);
        }
        menu.ShowAt(_accessButton);
    }

    private async Task SetAccessAsync(LoginRow row, DbLoginAccess access)
    {
        if (_logins is null || access == row.Login.Access) return;
        try
        {
            await _logins.SetAccessAsync(row.Name, access);
            _testResult.Text = $"{row.Name} now: {AccessText(access).ToLowerInvariant()}. Applies the next time {row.Name} starts RemoteMan.";
            await LoadUsersAsync(selectName: row.Name);
        }
        catch (DbLoginException ex) { Dialogs.Error("Couldn't change access", ex.Message, this); }
    }

    private async Task ToggleEnabledAsync()
    {
        if (_logins is null || Selected is not { } row) return;
        var enable = !row.Login.CanLogin;
        if (!enable)
        {
            var text = row.Login.Access == DbLoginAccess.Shared
                ? "Nobody can sign in with the shared login until it's turned back on. It keeps owning the data. Make sure you have your own admin login first."
                : $"{row.Name} can't sign in until you enable the login again. Their open connections close now.";
            if (!Dialogs.Confirm($"Disable {row.Name}?", text, "Disable", this)) return;
        }
        try
        {
            await _logins.SetEnabledAsync(row.Name, enable);
            _testResult.Text = enable ? $"Enabled {row.Name}" : $"Disabled {row.Name}";
            await LoadUsersAsync(selectName: row.Name);
        }
        catch (DbLoginException ex) { Dialogs.Error(enable ? "Couldn't enable the login" : "Couldn't disable the login", ex.Message, this); }
    }

    private async Task RemoveLoginAsync()
    {
        if (_logins is null || Selected is not { } row) return;
        if (!Dialogs.Confirm($"Remove {row.Name}?", "This removes the login and closes their open connections. Their name stays on the changes they made.", "Remove", this))
            return;
        try
        {
            var gone = await _logins.RemoveAsync(row.Name);
            _testResult.Text = gone ? $"Removed {row.Name}" : $"{row.Name} owns something in the database, so the login was disabled instead";
            await LoadUsersAsync();
        }
        catch (DbLoginException ex) { Dialogs.Error("Couldn't remove the login", ex.Message, this); }
    }

    private async Task ChangeMyPasswordAsync()
    {
        if (_current is null || _self is null) return;
        string? cs;
        try { cs = AdminConnectionString(_current); } catch (Exception) { return; }
        if (cs is null) return;
        var logins = new PostgresLogins(cs);
        var first = new TextBox { MinWidth = 240, PasswordChar = '●' };
        var second = new TextBox { MinWidth = 240, PasswordChar = '●' };
        var error = ErrorLine();
        var body = new StackPanel { Width = 420 };
        body.Children.Add(FormGrid(("New password", first), ("Again", second)));
        body.Children.Add(Small("RemoteMan updates the password in this data source for you."));
        body.Children.Add(error);
        while (true)
        {
            if (Dialogs.Choose("Change my password", "", ["Change", "Cancel"], this, body) != 0) return;
            var a = first.Text ?? ""; var b = second.Text ?? "";
            string? problem = a.Length < 8 ? "The password must be at least 8 characters." : a != b ? "The two passwords don't match." : null;
            if (problem is null)
            {
                try
                {
                    await logins.SetPasswordAsync(_self.Login, a);
                    UseNewOwnPassword(_self.Login, a);
                    return;
                }
                catch (DbLoginException ex) { problem = ex.Message; }
            }
            error.Text = problem;
            error.IsVisible = true;
        }
    }

    private void UseNewOwnPassword(string login, string password)
    {
        if (_current is null) return;
        var lines = _current.ConnectionStrings.Select(line =>
        {
            try
            {
                var b = new Npgsql.NpgsqlConnectionStringBuilder(line);
                if (!string.Equals(b.Username, login, StringComparison.Ordinal)) return line;
                b.Password = password;
                return b.ConnectionString;
            }
            catch (Exception) { return line; }
        }).ToList();
        _current.ConnectionStrings = lines;
        _conn.Text = string.Join("\n", lines);
        _settings.Save();
        _testResult.Text = "Password changed and saved in this data source.";
    }

    private void ShowConnectionString(string title, string login, string password)
    {
        if (_logins is null) return;
        var cs = PostgresLogins.ConnectionStringFor(_logins.ConnectionString, login, password);
        var box = new TextBox { Text = cs, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = Mono, FontSize = 11, Padding = new Thickness(6) };
        var copied = new TextBlock { Foreground = AvaloniaThemes.GetBrush("Ok"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        var copyCs = new Button { Content = "Copy connection string" };
        copyCs.Classes.Add("accent");
        copyCs.Click += async (_, _) => copied.Text = await CopyAsync(cs) ? "Copied the connection string" : "Select the text and copy it";
        var copyPw = new Button { Content = "Copy password", Margin = new Thickness(6, 0, 0, 0) };
        copyPw.Click += async (_, _) => copied.Text = await CopyAsync(password) ? "Copied the password" : "Select the text and copy it";
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(copyCs); buttons.Children.Add(copyPw); buttons.Children.Add(copied);
        var body = new StackPanel { Width = 470 };
        body.Children.Add(box);
        body.Children.Add(buttons);
        body.Children.Add(Small("They paste it into Data sources > Servers. They also need the team vault passphrase, which you share separately."));
        Dialogs.Choose(title, $"Send {login} this connection string. It holds the password and is shown only now.", ["Done"], this, body);
    }

    private async Task<bool> CopyAsync(string text)
    {
        try
        {
            if (Clipboard is not { } cb) return false;
            await cb.SetTextAsync(text);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static TextBlock Small(string text) => new()
    {
        Text = text, Foreground = AvaloniaThemes.GetBrush("Muted"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
    };

    private static TextBlock ErrorLine() => new()
    {
        Foreground = AvaloniaThemes.GetBrush("Bad"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), IsVisible = false,
    };

    private static Control WithGenerate(TextBox password)
    {
        var generate = new Button { Content = "Generate", Margin = new Thickness(6, 0, 0, 0) };
        generate.Click += (_, _) => password.Text = PostgresLogins.GeneratePassword();
        var row = new DockPanel();
        DockPanel.SetDock(generate, Dock.Right);
        row.Children.Add(generate);
        row.Children.Add(password);
        return row;
    }

    private static Grid FormGrid(params (string Label, Control Control)[] rows)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*") };
        for (var i = 0; i < rows.Length; i++)
        {
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock
            {
                Text = rows[i].Label, Foreground = AvaloniaThemes.GetBrush("Muted"), Margin = new Thickness(0, 6, 8, 0),
                VerticalAlignment = rows[i].Control is StackPanel ? VerticalAlignment.Top : VerticalAlignment.Center,
            };
            Grid.SetRow(label, i);
            g.Children.Add(label);
            rows[i].Control.Margin = new Thickness(0, 4, 0, 0);
            Grid.SetRow(rows[i].Control, i);
            Grid.SetColumn(rows[i].Control, 1);
            g.Children.Add(rows[i].Control);
        }
        return g;
    }

    private sealed record AccessChoice(StackPanel Panel, Func<DbLoginAccess> Get)
    {
        public DbLoginAccess Selected => Get();
    }

    private static AccessChoice AccessPicker(DbLoginAccess initial)
    {
        var panel = new StackPanel();
        var group = "access" + Guid.NewGuid().ToString("N");
        var buttons = new List<(RadioButton, DbLoginAccess)>();
        foreach (var (access, help) in new[]
                 {
                     (DbLoginAccess.ReadOnly, "Sees everything and connects, can't change entries"),
                     (DbLoginAccess.Edit, "Adds and changes entries, folders and credentials"),
                     (DbLoginAccess.Admin, "Can edit, and manages logins like this one"),
                 })
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = AccessText(access) });
            text.Children.Add(new TextBlock { Text = help, Foreground = AvaloniaThemes.GetBrush("Muted"), FontSize = 11 });
            var rb = new RadioButton { GroupName = group, Content = text, IsChecked = access == initial, Margin = new Thickness(0, 2, 0, 4) };
            buttons.Add((rb, access));
            panel.Children.Add(rb);
        }
        return new AccessChoice(panel, () => buttons.Where(b => b.Item1.IsChecked == true).Select(b => b.Item2).DefaultIfEmpty(initial).First());
    }
}
