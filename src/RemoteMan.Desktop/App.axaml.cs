using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using RemoteMan.App.Services;
using RemoteMan.Desktop.Platform;
using RemoteMan.Desktop.Views;

namespace RemoteMan.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // The shared code was written for WPF, where a text box's Text is never null. Keep it that way here.
        Views.DeferredCommand.Install();
        Avalonia.Controls.TextBox.TextProperty.Changed.AddClassHandler<Avalonia.Controls.TextBox>((t, _) => { if (t.Text is null) t.Text = ""; });
        // The shared view models reach the UI thread, clipboard and dialogs through this.
        RemoteMan.App.Platform.Ui.Platform = new AvaloniaPlatform();
        var settings = AppSettings.Load();
        // Before any window exists: every view looks its colours up as it's built.
        AvaloniaThemes.Apply(Resources, settings.Theme, settings.Shading);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            HostedAccount.Instance.Load(settings);
            RemoteMan.App.Updates.WhatsNew.CheckOnStart(RemoteMan.App.Updates.AppInfo.CurrentVersion, !File.Exists(RemoteMan.App.Services.AppPaths.Settings));
            desktop.MainWindow = new MainWindow(settings);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
