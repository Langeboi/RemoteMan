using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RemoteMan.App.ViewModels;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views.Chat;

/// <summary>
/// Team chat, docked on the right of the main window like on Windows: the contact list (groups, then people) and
/// one conversation at a time. # links an entry, ``` starts a code block, files and pictures can be attached,
/// dropped or pasted, and GIFs come from GIPHY. Everything it shows comes from the shared ChatViewModel.
/// </summary>
public sealed class ChatPanel : Border
{
    /// <summary>Drag format of entries dragged out of the tree.</summary>
    public const string EntryDragFormat = "RemoteMan.EntryId";

    private readonly ChatViewModel _vm;
    private readonly DockPanel _list = new();
    private readonly DockPanel _room = new();
    private readonly TextBox _filter = new() { PlaceholderText = "Search people and groups" };
    private readonly TextBlock _noPeople;
    private readonly TextBlock _emptyRoom;
    private readonly Button _leave;
    private readonly TextBox _input = new();
    private readonly ScrollViewer _messagesScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Border _composer = new();
    private readonly Popup _picker = new();
    private readonly ListBox _pickList = new();
    private readonly Popup _gifPicker = new();
    private readonly TextBox _gifSearch = new() { PlaceholderText = "Search GIPHY" };
    private readonly Border _headAvatar = new() { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Margin = new Thickness(4, 0, 8, 0) };
    private readonly TextBlock _headInitials = new() { FontSize = 10, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _headTitle = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _headSub = new() { FontSize = 11 };
    private readonly TextBlock _sending = new() { FontSize = 11, Margin = new Thickness(4, 0, 0, 6), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _attach, _gif, _send;
    private readonly TextBlock _pending = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _pendingBar = new() { Padding = new Thickness(12, 6) };
    private readonly TextBlock _header = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private bool _settingCaret;

    /// <summary>Supplies the entry for a dropped id (the main view model's store).</summary>
    public Func<Guid, RemoteMan.Core.Model.Entry?>? ResolveEntry { get; set; }

    private static IBrush B(string key) => AvaloniaThemes.GetBrush(key);
    internal static IBrush Hex(string? hex) => hex is { Length: > 0 } && Color.TryParse(hex, out var c) ? new SolidColorBrush(c) : B("Accent");

    public ChatPanel(ChatViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        Background = B("Panel");
        BorderBrush = B("Border");
        BorderThickness = new Thickness(1, 0, 0, 0);

        _noPeople = Muted("Nobody else here yet. People show up once they open RemoteMan on this database.", 11.5);
        _noPeople.Margin = new Thickness(12, 4, 12, 0);
        _emptyRoom = Muted("No messages yet. Say hi, or type # to link an entry.", 12);
        _emptyRoom.TextAlignment = TextAlignment.Center;
        _emptyRoom.Margin = new Thickness(24);
        _emptyRoom.VerticalAlignment = VerticalAlignment.Center;
        _emptyRoom.IsVisible = false;

        _leave = Flat("Leave", "Leave this group", (_, _) => _vm.LeaveGroupCommand.Execute(null));
        _leave.IsVisible = false;
        _attach = IconButton("M10.5,4.5 L5.2,9.8 A1.6,1.6 0 0 0 7.5,12.1 L13,6.6 A3,3 0 0 0 8.8,2.4 L3.2,8 A4.4,4.4 0 0 0 9.4,14.2 L13.5,10.1",
            "Send a file or picture (you can also drop or paste it here)", (_, _) => _vm.AttachCommand.Execute(null));
        _gif = new Button
        {
            Classes = { "flat" }, Height = 28, Padding = new Thickness(5, 0), VerticalAlignment = VerticalAlignment.Bottom,
            Content = new Border
            {
                BorderBrush = B("Muted"), BorderThickness = new Thickness(1.2), CornerRadius = new CornerRadius(3), Padding = new Thickness(3, 0, 3, 1),
                Child = new TextBlock { Text = "GIF", FontSize = 9, FontWeight = FontWeight.Bold, Foreground = B("Muted") },
            },
        };
        _gif.Click += (_, _) => _vm.ToggleGifPickerCommand.Execute(null);
        _send = new Button
        {
            Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(14), VerticalAlignment = VerticalAlignment.Bottom,
            Focusable = false, Background = B("Accent"), BorderThickness = new Thickness(0),
            Content = new Path { Data = Geometry.Parse("M1,7 L13,1 L9.5,13 L7,8 Z M7,8 L13,1"), Fill = B("OnAccent"), Stroke = B("OnAccent"), StrokeThickness = 0.8, Margin = new Thickness(-1, 1, 0, 0) },
        };
        ToolTip.SetTip(_send, "Send (Enter)");
        _send.Click += (_, _) => _vm.SendCommand.Execute(null);

        BuildList();
        BuildRoom();
        var grid = new Grid();
        grid.Children.Add(_list);
        grid.Children.Add(_room);
        Child = grid;

        vm.PropertyChanged += OnVmChanged;
        vm.FocusComposer += (_, _) => Dispatcher.UIThread.Post(FocusComposer, DispatcherPriority.Input);
        vm.ScrollToEnd += (_, _) => Dispatcher.UIThread.Post(() => _messagesScroll.ScrollToEnd(), DispatcherPriority.Loaded);
        vm.FocusGifSearch += (_, _) => Dispatcher.UIThread.Post(() => { _gifSearch.Focus(); _gifSearch.SelectAll(); }, DispatcherPriority.Input);
        vm.People.CollectionChanged += OnListsChanged;
        vm.Messages.CollectionChanged += OnListsChanged;
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) Dispatcher.UIThread.Post(FocusBest, DispatcherPriority.Input);
            else { _vm.IsPickerOpen = false; _vm.IsGifPickerOpen = false; }
        };
        Sync();
    }

    // ---------------- contact list ----------------

    private void BuildList()
    {
        var head = new DockPanel { Margin = new Thickness(12, 0, 4, 0) };
        var close = IconButton("M4,4 L12,12 M12,4 L4,12", "Close chat (Ctrl+Shift+M)", (_, _) => _vm.CloseCommand.Execute(null));
        close.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        var newGroup = new Button
        {
            Classes = { "flat" }, Height = 24, Padding = new Thickness(6, 0), Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5,
                Children =
                {
                    new Path { Data = Geometry.Parse("M5,0 V10 M0,5 H10"), Stroke = B("Link"), StrokeThickness = 1.4, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = "New group", Foreground = B("Link"), VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        ToolTip.SetTip(newGroup, "Make a group chat");
        newGroup.Click += (_, _) => _vm.NewGroupCommand.Execute(null);
        DockPanel.SetDock(newGroup, Dock.Right);
        head.Children.Add(newGroup);
        var bubble = new Path { Data = Geometry.Parse("M1.5,2.5 H14.5 V10.5 H6 L3,13.5 V10.5 H1.5 Z"), Stroke = B("Accent"), StrokeThickness = 1.4, StrokeJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(bubble, Dock.Left);
        head.Children.Add(bubble);
        var title = new TextBlock { Text = "Chat", FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong"), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(title, Dock.Left);
        head.Children.Add(title);
        _header.Foreground = B("Muted");
        head.Children.Add(_header);
        var headBorder = new Border { Height = 36, Background = B("Depth.Header"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 0, 1), Child = head };
        DockPanel.SetDock(headBorder, Dock.Top);
        _list.Children.Add(headBorder);

        _pendingBar.Background = B("AccentDim");
        _pending.Foreground = B("TextStrong");
        _pendingBar.Child = _pending;
        DockPanel.SetDock(_pendingBar, Dock.Top);
        _list.Children.Add(_pendingBar);

        _filter.Margin = new Thickness(10, 8, 10, 4);
        _filter.TextChanged += (_, _) => { if (_vm.Filter != (_filter.Text ?? "")) _vm.Filter = _filter.Text ?? ""; };
        _filter.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _vm.Groups.Concat(_vm.People).FirstOrDefault() is { } first) { _vm.OpenCommand.Execute(first); e.Handled = true; }
            else if (e.Key == Key.Escape) { _vm.CloseCommand.Execute(null); e.Handled = true; }
        };
        DockPanel.SetDock(_filter, Dock.Top);
        _list.Children.Add(_filter);

        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(Section("GROUPS"));
        stack.Children.Add(new ItemsControl { ItemsSource = _vm.Groups, ItemTemplate = new FuncDataTemplate<ChatContact>((c, _) => c is null ? null : ContactRow(c), false) });
        stack.Children.Add(Section("PEOPLE"));
        stack.Children.Add(new ItemsControl { ItemsSource = _vm.People, ItemTemplate = new FuncDataTemplate<ChatContact>((c, _) => c is null ? null : ContactRow(c), false) });
        stack.Children.Add(_noPeople);
        var scroll = new ScrollViewer { Content = stack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        SmoothScroll.SetIsEnabled(scroll, true);
        _list.Children.Add(scroll);
    }

    private Control ContactRow(ChatContact? c)
    {
        if (c is null) return new Panel();
        var avatar = new Panel { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
        if (c.IsGroup)
            avatar.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(16), Background = B("SelectRow"), BorderBrush = B("Depth.ButtonBorder"), BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = c.Initials, FontSize = 14, FontWeight = FontWeight.Bold, Foreground = B("Muted"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            });
        else
        {
            avatar.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(16), Background = Hex(c.Color),
                Child = new TextBlock { Text = c.Initials, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = B("Bg"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            });
            var dot = new Border
            {
                Width = 10, Height = 10, CornerRadius = new CornerRadius(5), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, -1, -1), BorderBrush = B("Panel"), BorderThickness = new Thickness(2),
            };
            dot.Bind(Border.BackgroundProperty, new ReflectionBinding(nameof(ChatContact.IsOnline)) { Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, IBrush>(on => on ? B("Ok") : B("Faint")) });
            avatar.Children.Add(dot);
        }
        var name = new TextBlock { Text = c.ShortTitle, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong"), TextTrimming = TextTrimming.CharacterEllipsis };
        var preview = new TextBlock { FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
        preview.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ChatContact.Preview)));
        preview.Bind(TextBlock.ForegroundProperty, new ReflectionBinding(nameof(ChatContact.HasUnread)) { Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, IBrush>(u => u ? B("Text") : B("Muted")) });
        var middle = new StackPanel { Margin = new Thickness(10, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Children = { name, preview } };
        var time = new TextBlock { Foreground = B("Faint"), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
        time.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ChatContact.TimeText)));
        var unread = new TextBlock { FontSize = 10, FontWeight = FontWeight.Bold, Foreground = B("OnAccent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        unread.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ChatContact.Unread)));
        var badge = new Border { Background = B("Accent"), CornerRadius = new CornerRadius(8), MinWidth = 16, Height = 16, Padding = new Thickness(4, 0), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 3, 0, 0), Child = unread };
        badge.Bind(IsVisibleProperty, new ReflectionBinding(nameof(ChatContact.HasUnread)));
        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Children = { time, badge } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("32,*,Auto") };
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(avatar);
        grid.Children.Add(middle);
        grid.Children.Add(right);
        var row = new Button
        {
            Classes = { "flat" }, Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 7), CornerRadius = new CornerRadius(0),
        };
        ToolTip.SetTip(row, c.Title);
        row.Click += (_, _) => _vm.OpenCommand.Execute(c);
        return row;
    }

    // ---------------- one conversation ----------------

    private void BuildRoom()
    {
        // Header: back, avatar, name and status, Leave and close.
        var head = new DockPanel { Margin = new Thickness(2, 0, 4, 0) };
        var back = IconButton("M10,3 L5,8 L10,13", "Back to the list (Esc)", (_, _) => _vm.BackCommand.Execute(null));
        back.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(back, Dock.Left);
        head.Children.Add(back);
        var close = IconButton("M4,4 L12,12 M12,4 L4,12", "Close chat (Ctrl+Shift+M)", (_, _) => _vm.CloseCommand.Execute(null));
        close.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        _leave.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_leave, Dock.Right);
        head.Children.Add(_leave);
        _headAvatar.Child = _headInitials;
        _headAvatar.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_headAvatar, Dock.Left);
        head.Children.Add(_headAvatar);
        _headTitle.Foreground = B("TextStrong");
        _headSub.Foreground = B("Muted");
        head.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _headTitle, _headSub } });
        var headBorder = new Border { Height = 44, Background = B("Depth.Header"), BorderBrush = B("Border"), BorderThickness = new Thickness(0, 0, 0, 1), Child = head };
        DockPanel.SetDock(headBorder, Dock.Top);
        _room.Children.Add(headBorder);

        // Composer: attach and GIF on the left, the message box, a round Send on the right.
        _input.Classes.Add("bare");
        _input.AcceptsReturn = true;
        _input.TextWrapping = TextWrapping.Wrap;
        _input.MinHeight = 28;
        _input.MaxHeight = 140;
        _input.Padding = new Thickness(2, 5);
        _input.VerticalContentAlignment = VerticalAlignment.Center;
        _input.Background = Brushes.Transparent;
        _input.BorderThickness = new Thickness(0);
        ToolTip.SetTip(_input, "Enter sends · Shift+Enter new line · # links an entry · ``` starts a code block");
        _input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        _input.TextChanged += (_, _) =>
        {
            if (_vm.Draft != (_input.Text ?? "")) _vm.Draft = _input.Text ?? "";
            UpdateQuery();
            UpdateSend();
        };
        _input.PropertyChanged += (_, e) => { if (e.Property == TextBox.CaretIndexProperty && !_settingCaret) UpdateQuery(); };
        _input.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            // The pickers are their own windows: close the # list once focus leaves the app.
            if (TopLevel.GetTopLevel(this) is Window { IsActive: false }) _vm.IsPickerOpen = false;
        }, DispatcherPriority.Background);
        _input.AddHandler(TextBox.PastingFromClipboardEvent, OnInputPaste, RoutingStrategies.Bubble);
        DragDrop.SetAllowDrop(_input, true);
        _input.AddHandler(DragDrop.DragOverEvent, OnInputDragOver);
        _input.AddHandler(DragDrop.DropEvent, OnInputDrop);

        var field = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
        Grid.SetColumn(_gif, 1);
        Grid.SetColumn(_input, 2);
        Grid.SetColumn(_send, 3);
        _input.Margin = new Thickness(2, 0);
        field.Children.Add(_attach);
        field.Children.Add(_gif);
        field.Children.Add(_input);
        field.Children.Add(_send);
        var fieldBorder = new Border
        {
            Background = B("Work"), BorderBrush = B("InputBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4, 3), Child = field,
        };
        _input.GotFocus += (_, _) => fieldBorder.BorderBrush = B("Accent");
        _input.LostFocus += (_, _) => fieldBorder.BorderBrush = B("InputBorder");
        _sending.Foreground = B("Muted");
        _composer.BorderBrush = B("Border");
        _composer.BorderThickness = new Thickness(0, 1, 0, 0);
        _composer.Padding = new Thickness(10, 8, 10, 10);
        _composer.Child = new StackPanel { Children = { _sending, fieldBorder } };
        DockPanel.SetDock(_composer, Dock.Bottom);
        _room.Children.Add(_composer);

        BuildLinkPicker();
        BuildGifPicker();

        // Messages.
        var items = new ItemsControl { ItemsSource = _vm.Messages, Margin = new Thickness(10, 6, 10, 10), ItemTemplate = new FuncDataTemplate<ChatMessageItem>((m, _) => m is null ? null : MessageRow(m), false) };
        _messagesScroll.Content = items;
        SmoothScroll.SetIsEnabled(_messagesScroll, true);
        DragDrop.SetAllowDrop(_messagesScroll, true);
        _messagesScroll.AddHandler(DragDrop.DragOverEvent, OnFilesDragOver);
        _messagesScroll.AddHandler(DragDrop.DropEvent, OnFilesDrop);
        var body = new Panel();
        body.Children.Add(_messagesScroll);
        body.Children.Add(_emptyRoom);
        body.Children.Add(_picker);
        body.Children.Add(_gifPicker);
        _room.Children.Add(body);
    }

    private Control MessageRow(ChatMessageItem? m)
    {
        if (m is null) return new Panel();
        var row = new StackPanel { Margin = m.IsContinuation ? new Thickness(0, 3, 0, 0) : new Thickness(0, 10, 0, 0) };
        if (m.HasDay)
        {
            var day = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), Margin = new Thickness(0, 4, 0, 10) };
            var l = new Border { Height = 1, Background = B("BorderSoft"), VerticalAlignment = VerticalAlignment.Center };
            var t = new TextBlock { Text = m.DayText, Foreground = B("Faint"), FontSize = 11, Margin = new Thickness(8, 0) };
            var r = new Border { Height = 1, Background = B("BorderSoft"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(t, 1);
            Grid.SetColumn(r, 2);
            day.Children.Add(l); day.Children.Add(t); day.Children.Add(r);
            row.Children.Add(day);
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("28,*") };
        var av = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Hex(m.Color), VerticalAlignment = VerticalAlignment.Top,
            Opacity = m.IsContinuation ? 0 : 1,
            Child = new TextBlock { Text = m.Initials, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = B("Bg"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        grid.Children.Add(av);
        var right = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        if (!m.IsContinuation)
        {
            var time = new TextBlock { Text = m.TimeText, Foreground = B("Faint"), FontSize = 11, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };
            ToolTip.SetTip(time, m.FullTime);
            right.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 1),
                Children = { new TextBlock { Text = m.Sender, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong") }, time },
            });
        }
        var blocks = new StackPanel { Opacity = m.IsPending || m.IsUnreadable ? 0.6 : 1 };
        foreach (var b in m.Blocks) blocks.Children.Add(Block(b, m));
        right.Children.Add(blocks);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        row.Children.Add(grid);
        return row;
    }

    private Control Block(object block, ChatMessageItem message) => block switch
    {
        ChatTextBlock t => TextBlockFor(t, message),
        ChatCardBlock c => Card(c.Link),
        ChatInviteBlock i => Invite(i.Link),
        ChatCodeBlock code => Code(code),
        ChatFileBlock f => FileBlock(f),
        _ => new TextBlock { Text = block.ToString() },
    };

    /// <summary>
    /// Text with links as clickable chips and `inline code` in the mono font. Plain text is selectable; a line with
    /// chips flows word by word around them (inline controls in a text block don't line up on Linux). Right-click:
    /// Copy message.
    /// </summary>
    private Control TextBlockFor(ChatTextBlock t, ChatMessageItem message)
    {
        var mono = (FontFamily?)Application.Current?.FindResource("MonoFont") ?? FontFamily.Default;
        Control result;
        if (t.Parts.All(p => p.Link is null))
        {
            var tb = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Foreground = B("Text"), FontSize = 12.5 };
            var inlines = new InlineCollection();
            foreach (var part in t.Parts)
            {
                if (part.Text == "\n") inlines.Add(new LineBreak());
                else if (part.IsCode) inlines.Add(new Run(part.Text) { FontFamily = mono, Background = B("SelectRow"), Foreground = B("TextStrong"), FontSize = 12 });
                else inlines.Add(new Run(part.Text));
            }
            tb.Inlines = inlines;
            result = tb;
        }
        else
        {
            // Lines of words and chips: a new line part starts a new wrap row.
            var lines = new StackPanel();
            var row = new WrapPanel();
            lines.Children.Add(row);
            foreach (var part in t.Parts)
            {
                if (part.Link is { } link) { row.Children.Add(Chip(link)); continue; }
                if (part.Text == "\n") { row = new WrapPanel(); lines.Children.Add(row); continue; }
                // Words keep the space after them, so the flow reads like normal text.
                foreach (var word in System.Text.RegularExpressions.Regex.Matches(part.Text, @"\S+\s*|\s+").Select(m => m.Value))
                {
                    var w = new TextBlock { Text = word, Foreground = B("Text"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Height = 22, Padding = new Thickness(0, 3, 0, 0) };
                    if (part.IsCode) { w.FontFamily = mono; w.Background = B("SelectRow"); w.Foreground = B("TextStrong"); w.FontSize = 12; }
                    row.Children.Add(w);
                }
            }
            result = lines;
        }
        var all = new MenuItem { Header = "Copy message" };
        all.Click += async (_, _) => await CopyText(message.PlainText);
        if (result is SelectableTextBlock sel)
        {
            var copy = new MenuItem { Header = "Copy", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
            copy.Click += async (_, _) => { if (sel.SelectedText is { Length: > 0 } s) await CopyText(s); };
            var select = new MenuItem { Header = "Select all" };
            select.Click += (_, _) => sel.SelectAll();
            sel.ContextMenu = new ContextMenu { Items = { copy, all, select } };
            sel.ContextMenu.Opening += (_, _) => copy.IsEnabled = sel.SelectedText is { Length: > 0 };
        }
        else result.ContextMenu = new ContextMenu { Items = { all } };
        return result;
    }

    private Button Chip(ChatLinkItem link)
    {
        var label = new TextBlock { Text = link.Label, Foreground = link.Exists ? B("Link") : B("Faint"), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        if (!link.Exists) label.TextDecorations = TextDecorations.Strikethrough;
        var chip = new Button
        {
            Classes = { "flat" }, Padding = new Thickness(3, 0, 6, 0), Height = 20, Margin = new Thickness(1, 1, 4, 1), VerticalAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand),
            Background = B("SelectRow"), BorderBrush = B("Depth.ButtonBorder"), BorderThickness = new Thickness(1), Focusable = false,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { KindIcon(link.Tag, 12), label } },
        };
        ToolTip.SetTip(chip, link.ToolTip);
        chip.Click += (_, _) => link.OpenCommand.Execute(null);
        return chip;
    }

    private static Control KindIcon(string tag, double size = 16)
    {
        var (data, brush) = tag switch
        {
            "SNIP" => ("M2,4 L6,8 L2,12 M8,12.5 H14", B("Muted")),
            "OX" => ("M2.5,3.5 h11 v9 h-11 z M5,6.5 h6 M5,9.5 h4", B("Warn")),
            "" => ("M8,2 A6,6 0 1 1 7.99,2 M8,5 V8.5 M8,11 V11.2", B("Faint")),
            _ => ((string?)null, (IBrush?)null),
        };
        var p = new Path { Classes = { "icon" }, Width = size, Height = size, Stretch = Stretch.Uniform };
        if (data is not null) { p.Data = Geometry.Parse(data); p.Stroke = brush; }
        else p.Data = AvaloniaIcons.KindGeometry(tag);
        return p;
    }

    private Control Card(ChatLinkItem link)
    {
        var detail = new TextBlock { Text = link.Detail, Foreground = B("Muted"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
        if (Application.Current?.FindResource("MonoFont") is FontFamily mono) detail.FontFamily = mono;
        var top = new DockPanel { Margin = new Thickness(10, 8) };
        var icon = KindIcon(link.Tag);
        icon.Margin = new Thickness(0, 0, 9, 0);
        DockPanel.SetDock(icon, Dock.Left);
        top.Children.Add(icon);
        top.Children.Add(new StackPanel { Children = { new TextBlock { Text = link.Label, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong"), TextTrimming = TextTrimming.CharacterEllipsis }, detail } });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (link.CanConnect)
        {
            var connect = new Button { Content = "Connect", Classes = { "accent" }, MinHeight = 22, Padding = new Thickness(10, 1) };
            connect.Click += (_, _) => link.ConnectCommand.Execute(null);
            buttons.Children.Add(connect);
        }
        var show = new Button { Content = "Show in tree", MinHeight = 22, Padding = new Thickness(10, 1) };
        ToolTip.SetTip(show, link.ToolTip);
        show.Click += (_, _) => link.OpenCommand.Execute(null);
        buttons.Children.Add(show);
        return new Border
        {
            Margin = new Thickness(0, 4, 0, 2), Background = B("Depth.Card"), BorderBrush = B("Depth.CardBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Child = new StackPanel
            {
                Children = { top, new Border { BorderBrush = B("BorderSoft"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 6), Child = buttons } },
            },
        };
    }

    private Control Invite(ChatLinkItem link)
    {
        var join = new Button { Content = "Join", Classes = { "accent" }, MinHeight = 22, Padding = new Thickness(10, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(join, "Watch the session live in a tab");
        join.Click += (_, _) => link.OpenCommand.Execute(null);
        DockPanel.SetDock(join, Dock.Right);
        var icon = new Path
        {
            Data = Geometry.Parse("M5,8 A2.2,2.2 0 1 1 5,7.99 M11.5,4 A2,2 0 1 1 11.5,3.99 M11.5,12 A2,2 0 1 1 11.5,11.99 M7,7 L9.6,5.2 M7,9 L9.6,10.8"),
            Stroke = B("Warn"), StrokeThickness = 1.4, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(icon, Dock.Left);
        var dock = new DockPanel { Margin = new Thickness(10, 8) };
        dock.Children.Add(join);
        dock.Children.Add(icon);
        dock.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = link.Link.Label, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong"), TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Shared session · invites last 10 minutes", Foreground = B("Muted"), FontSize = 11, Margin = new Thickness(0, 1, 0, 0) },
            },
        });
        return new Border { Margin = new Thickness(0, 4, 0, 2), Background = B("Depth.Card"), BorderBrush = B("Warn"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = dock };
    }

    /// <summary>Code, config or logs: mono, ten lines high until "Show all", scrolls sideways, one-click Copy.</summary>
    private Control Code(ChatCodeBlock code)
    {
        var mono = (FontFamily?)Application.Current?.FindResource("MonoFont") ?? FontFamily.Default;
        var text = new SelectableTextBlock { Text = code.Text, FontFamily = mono, FontSize = 11.5, Foreground = B("Text"), TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(8, 6) };
        var scroll = new ScrollViewer { Content = text, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 168 };
        var copyLabel = new TextBlock { Foreground = B("Link"), VerticalAlignment = VerticalAlignment.Center };
        copyLabel.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ChatCodeBlock.CopyText)) { Source = code });
        var copy = new Button
        {
            Classes = { "flat" }, Padding = new Thickness(6, 0), MinHeight = 20,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5,
                Children = { new Path { Data = Geometry.Parse("M2,4 H9 V12 H2 Z M5,4 V2 H12 V10 H9"), Stroke = B("Link"), StrokeThickness = 1.2, VerticalAlignment = VerticalAlignment.Center }, copyLabel },
            },
        };
        ToolTip.SetTip(copy, "Copy the code");
        copy.Click += (_, _) => code.CopyCommand.Execute(null);
        DockPanel.SetDock(copy, Dock.Right);
        var toggle = new Button { Classes = { "flat" }, Padding = new Thickness(6, 0), MinHeight = 20, Foreground = B("Link"), IsVisible = code.IsLong };
        toggle.Bind(ContentControl.ContentProperty, new ReflectionBinding(nameof(ChatCodeBlock.ToggleText)) { Source = code });
        toggle.Click += (_, _) => code.ToggleCommand.Execute(null);
        DockPanel.SetDock(toggle, Dock.Right);
        void Size()
        {
            scroll.MaxHeight = code.IsExpanded ? 440 : 168;
            scroll.VerticalScrollBarVisibility = code.IsExpanded ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        }
        code.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ChatCodeBlock.IsExpanded)) Size(); };
        Size();
        var title = new TextBlock { Text = code.Title, Foreground = B("Faint"), FontFamily = mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var head = new DockPanel { Children = { copy, toggle, title } };
        var dock = new DockPanel();
        var headBorder = new Border { BorderBrush = B("BorderSoft"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(8, 0, 2, 0), Height = 26, Child = head };
        DockPanel.SetDock(headBorder, Dock.Top);
        dock.Children.Add(headBorder);
        dock.Children.Add(scroll);
        return new Border { Margin = new Thickness(0, 4, 0, 2), Background = B("Work"), BorderBrush = B("BorderSoft"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = dock };
    }

    /// <summary>A file: pictures and GIFs show (and play) inline; anything else is a card with Open and Save.</summary>
    private Control FileBlock(ChatFileBlock f)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 2), HorizontalAlignment = HorizontalAlignment.Left };
        var img = new GifImage { MaxWidth = 260, MaxHeight = 220, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        img.Bind(GifImage.PictureProperty, new ReflectionBinding(nameof(ChatFileBlock.Image)) { Source = f });
        var pic = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(4), BorderBrush = B("BorderSoft"), BorderThickness = new Thickness(1),
            Background = B("Work"), Cursor = new Cursor(StandardCursorType.Hand), Child = img, ClipToBounds = true,
        };
        ToolTip.SetTip(pic, f.Name);
        pic.Bind(IsVisibleProperty, new ReflectionBinding(nameof(ChatFileBlock.ShowImage)) { Source = f });
        pic.DoubleTapped += (_, _) => f.OpenCommand.Execute(null);
        var open = new MenuItem { Header = "Open" }; open.Click += (_, _) => f.OpenCommand.Execute(null);
        var copyPic = new MenuItem { Header = "Copy picture" }; copyPic.Click += (_, _) => f.CopyImageCommand.Execute(null);
        var save = new MenuItem { Header = "Save as…" }; save.Click += (_, _) => f.SaveCommand.Execute(null);
        pic.ContextMenu = new ContextMenu { Items = { open, copyPic, save } };
        panel.Children.Add(pic);

        var status = new TextBlock { Foreground = B("Faint"), FontSize = 11, Margin = new Thickness(0, 2, 0, 0) };
        status.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ChatFileBlock.Status)) { Source = f });
        status.Bind(IsVisibleProperty, new ReflectionBinding(nameof(ChatFileBlock.Status)) { Source = f, Converter = new Avalonia.Data.Converters.FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s)) });
        panel.Children.Add(status);

        var badge = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(3), Background = B("Inset"), BorderBrush = B("BorderSoft"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 9, 0),
            Child = new TextBlock { Text = f.Badge, FontSize = 9.5, FontWeight = FontWeight.SemiBold, Foreground = B("Accent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        DockPanel.SetDock(badge, Dock.Left);
        var openB = new Button { Classes = { "flat" }, Content = "Open", Foreground = B("Link"), Padding = new Thickness(0), Margin = new Thickness(0, 0, 14, 0) };
        openB.Click += (_, _) => f.OpenCommand.Execute(null);
        var saveB = new Button { Classes = { "flat" }, Content = "Save as…", Foreground = B("Link"), Padding = new Thickness(0) };
        saveB.Click += (_, _) => f.SaveCommand.Execute(null);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0), Children = { openB, saveB } };
        DockPanel.SetDock(actions, Dock.Bottom);
        var name = new TextBlock { Text = f.Name, FontWeight = FontWeight.SemiBold, Foreground = B("TextStrong"), TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(name, f.Name);
        var card = new Border
        {
            Background = B("Depth.Card"), BorderBrush = B("Depth.CardBorder"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), MinWidth = 220, MaxWidth = 290, Margin = new Thickness(0, 2, 0, 0),
            Child = new DockPanel
            {
                Margin = new Thickness(8, 7),
                Children = { badge, actions, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, new TextBlock { Text = f.Detail, Foreground = B("Muted"), FontSize = 11 } } } },
            },
        };
        card.Bind(IsVisibleProperty, new ReflectionBinding(nameof(ChatFileBlock.IsFile)) { Source = f });
        panel.Children.Add(card);
        return panel;
    }

    // ---------------- pickers ----------------

    private void BuildLinkPicker()
    {
        _pickList.ItemsSource = _vm.PickItems;
        _pickList.MaxHeight = 260;
        _pickList.Focusable = false;
        _pickList.Background = Brushes.Transparent;
        _pickList.ItemTemplate = new FuncDataTemplate<ChatPickItem>((p, _) =>
        {
            if (p is null) return new Panel();
            var icon = KindIcon(p.Tag);
            icon.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(icon, Dock.Left);
            var path = new TextBlock { Text = p.Path, Foreground = B("Faint"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 130, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(path, Dock.Right);
            return new DockPanel { Children = { icon, path, new TextBlock { Text = p.Name, Foreground = B("Text"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } } };
        }, true);
        _pickList.SelectionChanged += (_, _) => { if (_pickList.SelectedItem is ChatPickItem s && !ReferenceEquals(_vm.PickSelected, s)) _vm.PickSelected = s; };
        _pickList.Tapped += (_, e) =>
        {
            if ((e.Source as Control)?.DataContext is ChatPickItem item) { _vm.Pick(item); e.Handled = true; }
        };
        _picker.Child = new Border
        {
            Background = B("ButtonBg"), BorderBrush = B("ButtonBorder"), BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Link an entry, folder, credential or snippet", Foreground = B("Faint"), FontSize = 11, Margin = new Thickness(10, 6, 10, 4) },
                    _pickList,
                    new TextBlock { Text = "↑↓ pick    Enter or Tab  link    Esc  close", Foreground = B("Faint"), FontSize = 11, Margin = new Thickness(10, 4, 10, 6) },
                },
            },
        };
        _picker.PlacementTarget = _composer;
        _picker.Placement = PlacementMode.Top;
        _picker.IsLightDismissEnabled = false;
        _picker.Focusable = false;
    }

    private void BuildGifPicker()
    {
        _gifSearch.TextChanged += (_, _) => { if (_vm.GifQuery != (_gifSearch.Text ?? "")) _vm.GifQuery = _gifSearch.Text ?? ""; };
        _gifSearch.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { _vm.IsGifPickerOpen = false; _input.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter && _vm.GifResults.FirstOrDefault() is { } first) { _vm.PickGifCommand.Execute(first); e.Handled = true; }
        };
        ToolTip.SetTip(_gifSearch, "Search GIPHY; empty shows what's trending");
        var status = new TextBlock { FontSize = 11, Foreground = B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis };
        status.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ChatViewModel.GifStatus)) { Source = _vm });
        var powered = new TextBlock { Text = "Powered by GIPHY", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = B("Faint") };
        DockPanel.SetDock(powered, Dock.Right);
        var foot = new DockPanel { Margin = new Thickness(0, 6, 0, 0), Children = { powered, status } };
        DockPanel.SetDock(foot, Dock.Bottom);
        DockPanel.SetDock(_gifSearch, Dock.Top);
        var results = new ItemsControl
        {
            ItemsSource = _vm.GifResults,
            ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel()),
            ItemTemplate = new FuncDataTemplate<GifPickItem>((g, _) =>
            {
                if (g is null) return new Panel();
                var img = new GifImage { Stretch = Stretch.UniformToFill };
                img.Bind(GifImage.PictureProperty, new ReflectionBinding(nameof(GifPickItem.Preview)));
                var b = new Button
                {
                    Classes = { "flat" }, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 4), Width = 96, Height = 80,
                    Content = new Border { Background = B("Work"), Width = 96, Height = 80, ClipToBounds = true, Child = img },
                };
                ToolTip.SetTip(b, g.Title);
                b.Click += (_, _) => _vm.PickGifCommand.Execute(g);
                return b;
            }, true),
        };
        var scroll = new ScrollViewer { Height = 260, Margin = new Thickness(0, 8, 0, 0), Content = results, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _gifPicker.Child = new Border
        {
            Background = B("ButtonBg"), BorderBrush = B("ButtonBorder"), BorderThickness = new Thickness(1),
            Child = new DockPanel { Margin = new Thickness(8), Children = { _gifSearch, foot, scroll } },
        };
        _gifPicker.PlacementTarget = _composer;
        _gifPicker.Placement = PlacementMode.Top;
        _gifPicker.IsLightDismissEnabled = false;
    }

    // ---------------- keeping in step with the view model ----------------

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.Current):
            case nameof(ChatViewModel.IsListShown):
            case nameof(ChatViewModel.PendingShareText):
            case nameof(ChatViewModel.HeaderText):
            case nameof(ChatViewModel.SendingText):
            case nameof(ChatViewModel.IsSending):
            case nameof(ChatViewModel.CanSendFiles):
            case nameof(ChatViewModel.GifButtonTip):
                Sync();
                break;
            case nameof(ChatViewModel.Draft):
                if ((_input.Text ?? "") != _vm.Draft) _input.Text = _vm.Draft;
                UpdateSend();
                break;
            case nameof(ChatViewModel.Filter):
                if ((_filter.Text ?? "") != _vm.Filter) _filter.Text = _vm.Filter;
                UpdateEmptyStates();
                break;
            case nameof(ChatViewModel.IsPickerOpen):
                _picker.Width = _composer.Bounds.Width;
                _picker.IsOpen = _vm.IsPickerOpen && IsEffectivelyVisible;
                break;
            case nameof(ChatViewModel.IsGifPickerOpen):
                _gifPicker.Width = _composer.Bounds.Width;
                _gifPicker.IsOpen = _vm.IsGifPickerOpen && IsEffectivelyVisible;
                break;
            case nameof(ChatViewModel.PickSelected):
                if (!ReferenceEquals(_pickList.SelectedItem, _vm.PickSelected)) _pickList.SelectedItem = _vm.PickSelected;
                if (_vm.PickSelected is { } sel) _pickList.ScrollIntoView(sel);
                break;
        }
    }

    private void Sync()
    {
        _list.IsVisible = _vm.IsListShown;
        _room.IsVisible = _vm.IsRoomShown;
        _header.Text = _vm.HeaderText;
        _pending.Text = _vm.PendingShareText;
        _pendingBar.IsVisible = _vm.PendingShareText.Length > 0;
        _sending.Text = _vm.SendingText;
        _sending.IsVisible = _vm.IsSending;
        _attach.IsVisible = _gif.IsVisible = _vm.CanSendFiles;
        ToolTip.SetTip(_gif, _vm.GifButtonTip);
        if (_vm.Current is { } c)
        {
            _headTitle.Text = c.ShortTitle;
            ToolTip.SetTip(_headTitle, c.Title);
            _headSub.Text = c.SubTitle;
            _headInitials.Text = c.Initials;
            _headAvatar.Background = c.IsGroup ? B("SelectRow") : Hex(c.Color);
            _headInitials.Foreground = c.IsGroup ? B("Muted") : B("Bg");
            _input.PlaceholderText = $"Message {c.ShortTitle}  ·  # to link";
        }
        if ((_input.Text ?? "") != _vm.Draft) _input.Text = _vm.Draft;
        UpdateEmptyStates();
        UpdateSend();
    }

    private void OnListsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyStates();

    private void UpdateEmptyStates()
    {
        _noPeople.IsVisible = _vm.People.Count == 0 && _vm.Filter.Length == 0;
        _emptyRoom.IsVisible = _vm.Current is not null && _vm.Messages.Count == 0;
        _leave.IsVisible = _vm.Current is { IsGroup: true, IsEveryone: false };
        if (_vm.Current is { } c) _headSub.Text = c.SubTitle;
    }

    private void UpdateSend() => _send.Background = string.IsNullOrEmpty(_input.Text) ? B("BorderSoft") : B("Accent");

    private void FocusComposer()
    {
        if (_vm.Current is null) { _filter.Focus(); return; }
        _input.Focus();
        _settingCaret = true;
        var len = (_input.Text ?? "").Length;
        _input.CaretIndex = Math.Min(_vm.CaretAfterInsert > 0 ? _vm.CaretAfterInsert : len, len);
        _settingCaret = false;
    }

    private void FocusBest()
    {
        if (_vm.Current is null) _filter.Focus(); else _input.Focus();
    }

    // ---------------- composer ----------------

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm.IsPickerOpen)
        {
            switch (e.Key)
            {
                case Key.Down: _vm.MovePick(1); e.Handled = true; return;
                case Key.Up: _vm.MovePick(-1); e.Handled = true; return;
                case Key.Enter or Key.Tab: _vm.Pick(null); e.Handled = true; return;
                case Key.Escape: _vm.IsPickerOpen = false; e.Handled = true; return;
            }
        }
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            // Inside an open ``` block, Enter is a new line; closing the block makes Enter send again.
            if (InOpenFence()) return;
            if ((_input.Text ?? "") != _vm.Draft) _vm.Draft = _input.Text ?? "";
            _vm.SendCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Shift)
        {
            // Shift+Enter: a new line (the box would otherwise ignore the modifier).
            var text = _input.Text ?? "";
            var caret = Math.Min(_input.CaretIndex, text.Length);
            _input.Text = text[..caret] + "\n" + text[caret..];
            _input.CaretIndex = caret + 1;
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && string.IsNullOrEmpty(_input.Text))
        {
            _vm.BackCommand.Execute(null);
            e.Handled = true;
        }
    }

    private bool InOpenFence()
    {
        var text = _input.Text ?? "";
        var before = text[..Math.Min(_input.CaretIndex, text.Length)];
        var n = 0;
        foreach (var line in before.Split('\n'))
            if (line.TrimStart().StartsWith("```") && line.Split("```").Length == 2) n++;
        return n % 2 == 1;
    }

    private void UpdateQuery()
    {
        if (!_input.IsFocused) return;
        _vm.UpdateQuery(_input.Text ?? "", _input.CaretIndex);
    }

    /// <summary>Paste: files copied in a file manager, or a picture (a screenshot), are sent after asking; text pastes as usual.</summary>
    private async void OnInputPaste(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { CanSendFiles: true, Current: not null } || TopLevel.GetTopLevel(this)?.Clipboard is not { } clip) return;
        try
        {
            if (await clip.TryGetTextAsync() is { Length: > 0 }) return;
            e.Handled = true;
            if (await clip.TryGetFilesAsync() is { } files && files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() is { Count: > 0 } paths)
            {
                await _vm.SendFilesAsync(paths, ask: true);
                return;
            }
            if (await clip.TryGetBitmapAsync() is { } bmp)
            {
                using var ms = new MemoryStream();
                bmp.Save(ms);
                await _vm.SendClipboardImageAsync(ms.ToArray(), bmp.PixelSize.Width, bmp.PixelSize.Height);
            }
        }
        catch (Exception) { /* clipboard busy: nothing pasted */ }
    }

    private static Guid? DraggedEntry(DragEventArgs e) =>
        e.DataTransfer.TryGetText() is { } s && s.StartsWith(EntryDragFormat + ":") && Guid.TryParse(s[(EntryDragFormat.Length + 1)..], out var id) ? id : null;

    private static List<string>? DroppedFiles(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles() is { } files && files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() is { Count: > 0 } list ? list : null;

    private void OnFilesDragOver(object? sender, DragEventArgs e)
    {
        if (DroppedFiles(e) is null || _vm is not { CanSendFiles: true, Current: not null }) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnFilesDrop(object? sender, DragEventArgs e)
    {
        if (DroppedFiles(e) is not { } files) return;
        e.Handled = true;
        _ = _vm.SendFilesAsync(files);
    }

    private void OnInputDragOver(object? sender, DragEventArgs e)
    {
        if (DroppedFiles(e) is not null) { OnFilesDragOver(sender, e); return; }
        if (DraggedEntry(e) is null) return;
        e.DragEffects = DragDropEffects.Link;
        e.Handled = true;
    }

    private void OnInputDrop(object? sender, DragEventArgs e)
    {
        if (DroppedFiles(e) is not null) { OnFilesDrop(sender, e); return; }
        if (DraggedEntry(e) is not { } id || ResolveEntry?.Invoke(id) is not { } entry) return;
        _vm.ShareEntry(entry);
        e.Handled = true;
    }

    // ---------------- little helpers ----------------

    private async Task CopyText(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
    }

    private static TextBlock Muted(string text, double size) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, Foreground = B("Muted") };

    private static TextBlock Section(string text) => new()
    {
        Text = text, Foreground = B("Faint"), FontSize = 10.5, FontWeight = FontWeight.SemiBold, Margin = new Thickness(12, 10, 12, 4), LetterSpacing = 0.6,
    };

    private static Button Flat(string text, string tip, EventHandler<RoutedEventArgs> click)
    {
        var b = new Button { Classes = { "flat" }, Content = text, Height = 24, Padding = new Thickness(6, 0) };
        ToolTip.SetTip(b, tip);
        b.Click += click;
        return b;
    }

    private static Button IconButton(string data, string tip, EventHandler<RoutedEventArgs> click)
    {
        var b = new Button
        {
            Classes = { "flat" }, Width = 28, Height = 28, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Bottom,
            Content = new Path { Classes = { "icon", "muted" }, Data = Geometry.Parse(data) },
        };
        ToolTip.SetTip(b, tip);
        b.Click += click;
        return b;
    }
}
