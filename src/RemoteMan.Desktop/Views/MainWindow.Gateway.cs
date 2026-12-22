using Avalonia.Controls;
using RemoteMan.Desktop.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteMan.App.Services;
using RemoteMan.Core.Storage;
using RemoteMan.Desktop.Views.Integrations;

namespace RemoteMan.Desktop.Views;

/// <summary>The Gateway pill in the status bar (only when this computer has a gateway) and Gateway settings.</summary>
public partial class MainWindow
{
    private GatewayStatusBox? _gwBox;
    private string? _gwLed;
    private DispatcherTimer? _gwRipple;

    private void SetUpGateway()
    {
        var gw = GatewayService.Instance;
        void OnChanged() => Dispatcher.UIThread.Post(SyncGatewayPill);
        gw.Changed += OnChanged;
        Closed += (_, _) => { gw.Changed -= OnChanged; _gwRipple?.Stop(); };
        SyncGatewayPill();
    }

    private void SyncGatewayPill()
    {
        var gw = GatewayService.Instance;
        GwButton.IsVisible = gw.IsConfigured;
        if (!gw.IsConfigured) { GwButton.Flyout?.Hide(); _gwRipple?.Stop(); _gwLed = null; return; }
        var site = gw.LiveSites.FirstOrDefault(s => string.Equals(s.Name, gw.ActiveSite, StringComparison.OrdinalIgnoreCase));
        var (led, tip) = gw.Mode == GatewayMode.Disconnected ? ("Faint", "Gateway: disconnected (direct connections only)") : gw.State switch
        {
            GatewayState.Down => ("Bad", $"Gateway: can't reach the relay {gw.RelayHost}"),
            GatewayState.Connecting => ("Accent", $"Gateway: connecting to {gw.RelayHost}"),
            _ when site is { Online: false } => ("Warn", $"Gateway: {site.Name} is offline"),
            _ => ("Ok", $"Gateway: connected to {gw.RelayHost}{(gw.Latency is { } l ? $" ({l.TotalMilliseconds:0} ms)" : "")}"),
        };
        ToolTip.SetTip(GwButton, tip);
        if (led == _gwLed) return;
        _gwLed = led;
        GwLed.Fill = AvaloniaThemes.GetBrush(led);
        GwHalo.Fill = AvaloniaThemes.GetBrush(led);

        // A slow ripple from the LED while it's up (or connecting); none when something's wrong.
        _gwRipple?.Stop();
        GwHalo.Opacity = 0;
        if (led is not ("Ok" or "Accent")) return;
        var span = led == "Accent" ? 1.1 : 2.4;
        var started = DateTime.UtcNow;
        _gwRipple = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) =>
        {
            var f = (DateTime.UtcNow - started).TotalSeconds % span / span;
            GwHalo.Opacity = 0.55 * (1 - f);
            GwHalo.RenderTransform = new ScaleTransform(0.7 + 1.2 * f, 0.7 + 1.2 * f);
        });
        _gwRipple.Start();
    }

    private void OnGwFlyoutOpened(object? sender, EventArgs e)
    {
        if (_gwBox is not null) return;
        _gwBox = new GatewayStatusBox();
        _gwBox.SettingsRequested += () =>
        {
            GwButton.Flyout?.Hide();
            Dispatcher.UIThread.Post(OpenGatewaySettings, DispatcherPriority.Background);
        };
        if (GwButton.Flyout is Flyout f) f.Content = _gwBox;
    }

    private void OpenGatewaySettings()
    {
        // Setting up or removing the gateway closes its forwarders, the database's among them: reopen the data
        // source so it connects on the new path straight away.
        if (GatewayDialog.Show(this, _settings) && _settings.Active.Kind != DataSourceKind.Sqlite)
            _ = _vm.ReloadDataSourceAsync();
        SyncGatewayPill();
    }
}
