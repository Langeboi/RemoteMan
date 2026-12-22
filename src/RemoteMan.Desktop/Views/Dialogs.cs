using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace RemoteMan.Desktop.Views;

/// <summary>
/// The shared view models ask their questions synchronously (Confirm, Choose, PromptPassword), like WPF's
/// ShowDialog. Here the dialog runs in a nested dispatcher frame, so the UI stays live while the caller waits.
/// </summary>
public static class Dialogs
{
    public static Window? Owner { get; set; }

    /// <summary>Shows <paramref name="dlg"/> modally and returns its result once it closes.</summary>
    public static T? RunModal<T>(Window dlg, Window? owner = null)
    {
        owner ??= Owner;
        if (owner is null || !owner.IsVisible)
        {
            // No window to sit on yet (startup): a plain window, still waited for.
            var done = new DispatcherFrame();
            T? r = default;
            dlg.Closed += (_, _) => done.Continue = false;
            dlg.Show();
            Dispatcher.UIThread.PushFrame(done);
            if (dlg.Tag is T t) r = t;
            return r;
        }
        var frame = new DispatcherFrame();
        var task = dlg.ShowDialog<T>(owner);
        task.ContinueWith(_ => Dispatcher.UIThread.Post(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.UIThread.PushFrame(frame);
        return task.IsCompletedSuccessfully ? task.Result : default;
    }

    private static Window Shell(string title, Control body, double width = 440) => new()
    {
        Title = title,
        Width = width,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new Border { Padding = new Thickness(20, 18, 20, 16), Child = body },
    };

    private static TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8),
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Body(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16), MaxWidth = 520,
    };

    /// <summary>A question with buttons; the index picked, or -1 when closed. The first button is the default.</summary>
    public static int Choose(string title, string text, string[] buttons, Window? owner = null, Control? extra = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel();
        panel.Children.Add(Heading(title));
        if (text.Length > 0) panel.Children.Add(Body(text));
        if (extra is not null)
        {
            // Asked again after a problem: the same controls, with what was typed, move to the new dialog.
            if (extra.Parent is Panel old) old.Children.Remove(extra);
            extra.Margin = new Thickness(0, 0, 0, 16);
            panel.Children.Add(extra);
        }
        panel.Children.Add(row);
        var w = Shell(title, panel, extra is null ? 440 : Math.Max(440, (double.IsNaN(extra.Width) ? 400 : extra.Width) + 40));
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            var b = new Button { Content = buttons[i], MinWidth = 80, IsDefault = i == 0 };
            if (i == 0) b.Classes.Add("accent");
            b.Click += (_, _) => { w.Tag = index; w.Close(index); };
            row.Children.Add(b);
        }
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(-1); };
        var r = RunModal<int?>(w, owner);
        return r ?? -1;
    }

    /// <summary>A message with an OK button.</summary>
    public static void Info(string title, string text, Window? owner = null) => Choose(title, text, ["OK"], owner);

    /// <summary>Something went wrong: a message with an OK button.</summary>
    public static void Error(string title, string text, Window? owner = null) => Choose(title, text, ["OK"], owner);

    /// <summary>Opens a file; null when cancelled. Patterns like "*.pfx".</summary>
    public static async Task<string?> PickFileAsync(Window owner, string title, string? folder = null, params (string Name, string[] Patterns)[] filters)
    {
        var sp = owner.StorageProvider;
        var opts = new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = title, AllowMultiple = false,
            FileTypeFilter = filters.Select(f => new Avalonia.Platform.Storage.FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList(),
        };
        if (folder is not null && Directory.Exists(folder)) opts.SuggestedStartLocation = await sp.TryGetFolderFromPathAsync(new Uri(Path.GetFullPath(folder)));
        var files = await sp.OpenFilePickerAsync(opts);
        return files.Count > 0 ? Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(files[0]) : null;
    }

    /// <summary>A destructive question: true means go ahead.</summary>
    public static bool Confirm(string title, string text, string action, Window? owner = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel();
        panel.Children.Add(Heading(title));
        panel.Children.Add(Body(text));
        panel.Children.Add(row);
        var w = Shell(title, panel);
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        var go = new Button { Content = action, MinWidth = 80 };
        go.Classes.Add("danger");
        cancel.Click += (_, _) => { w.Tag = false; w.Close(false); };
        go.Click += (_, _) => { w.Tag = true; w.Close(true); };
        row.Children.Add(cancel);
        row.Children.Add(go);
        return RunModal<bool?>(w, owner) == true;
    }

    /// <summary>Asks for a password; null on cancel.</summary>
    public static string? PromptPassword(string prompt, Window? owner = null) =>
        PromptText("Password", prompt, "", password: true, owner);

    public static string? PromptText(string title, string prompt, string initial, bool password = false, Window? owner = null)
    {
        var box = new TextBox { Text = initial, PasswordChar = password ? '●' : default, Margin = new Thickness(0, 0, 0, 16) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel();
        panel.Children.Add(Heading(title));
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(box);
        panel.Children.Add(row);
        var w = Shell(title, panel);
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        var ok = new Button { Content = "OK", MinWidth = 80, IsDefault = true };
        ok.Classes.Add("accent");
        cancel.Click += (_, _) => w.Close(null);
        ok.Click += (_, _) => { w.Tag = box.Text ?? ""; w.Close(box.Text ?? ""); };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        w.Opened += (_, _) => box.Focus();
        return RunModal<string?>(w, owner);
    }

    /// <summary>"Reopen your tabs?" at startup, with a remember box.</summary>
    public static (bool Yes, bool Remember) AskWithRemember(string title, string text, string yes, string no, string remember, Window? owner = null)
    {
        var check = new CheckBox { Content = remember, Margin = new Thickness(0, 0, 0, 16) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel();
        panel.Children.Add(Heading(title));
        panel.Children.Add(Body(text));
        panel.Children.Add(check);
        panel.Children.Add(row);
        var w = Shell(title, panel);
        var n = new Button { Content = no, MinWidth = 80, IsCancel = true };
        var y = new Button { Content = yes, MinWidth = 80, IsDefault = true };
        y.Classes.Add("accent");
        n.Click += (_, _) => { w.Tag = false; w.Close(false); };
        y.Click += (_, _) => { w.Tag = true; w.Close(true); };
        row.Children.Add(n);
        row.Children.Add(y);
        var r = RunModal<bool?>(w, owner) == true;
        return (r, check.IsChecked == true);
    }
}
