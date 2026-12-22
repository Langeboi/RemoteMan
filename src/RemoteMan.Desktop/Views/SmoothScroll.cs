using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace RemoteMan.Desktop.Views;

/// <summary>
/// Calm, smooth mouse-wheel scrolling for long pages (dashboard, overview), as on Windows.
/// Some mice and touchpads on Linux report very large or very many wheel events, which made a page race away.
/// This moves a fixed <see cref="PixelsPerNotch"/> per wheel notch, caps how far one event can move,
/// and eases the movement over a few frames.
/// Usage: v:SmoothScroll.IsEnabled="True" on a ScrollViewer.
/// </summary>
public sealed class SmoothScroll
{
    /// <summary>Pixels per wheel notch: about two dashboard rows.</summary>
    public const double PixelsPerNotch = 48;
    /// <summary>The most one wheel event may count as, in notches.</summary>
    private const double MaxNotchesPerEvent = 1.5;
    /// <summary>Time constant of the ease, in seconds.</summary>
    private const double Tau = 0.045;

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<SmoothScroll, ScrollViewer, bool>("IsEnabled");

    public static bool GetIsEnabled(ScrollViewer s) => s.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(ScrollViewer s, bool value) => s.SetValue(IsEnabledProperty, value);

    private static readonly AttachedProperty<SmoothScroll?> StateProperty =
        AvaloniaProperty.RegisterAttached<SmoothScroll, ScrollViewer, SmoothScroll?>("State");

    static SmoothScroll()
    {
        IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>((sv, e) =>
        {
            if (e.NewValue is true)
            {
                sv.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
                sv.DetachedFromVisualTree += OnDetached;
            }
            else
            {
                sv.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheel);
                sv.DetachedFromVisualTree -= OnDetached;
                sv.GetValue(StateProperty)?.Stop();
            }
        });
    }

    private static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) =>
        (sender as ScrollViewer)?.GetValue(StateProperty)?.Stop();

    private static void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || e.Delta.Y == 0) return;
        if (e.KeyModifiers != KeyModifiers.None) return;   // Ctrl+wheel and Shift+wheel keep their usual meaning
        var scrollable = sv.Extent.Height - sv.Viewport.Height;
        if (scrollable <= 0) return;
        // A scrollable area inside the page (a list, a text box) scrolls itself first.
        for (var v = e.Source as Visual; v is not null && !ReferenceEquals(v, sv); v = v.GetVisualParent())
        {
            if (v is ScrollViewer inner && inner.Extent.Height > inner.Viewport.Height)
            {
                var up = e.Delta.Y > 0;
                if (up ? inner.Offset.Y > 0 : inner.Offset.Y < inner.Extent.Height - inner.Viewport.Height - 0.5) return;
            }
        }
        var state = sv.GetValue(StateProperty);
        if (state is null) { state = new SmoothScroll(sv); sv.SetValue(StateProperty, state); }
        var notches = Math.Clamp(e.Delta.Y, -MaxNotchesPerEvent, MaxNotchesPerEvent);
        state.ScrollBy(-notches * PixelsPerNotch, scrollable);
        e.Handled = true;
    }

    private readonly ScrollViewer _viewer;
    private readonly Stopwatch _clock = new();
    private DispatcherTimer? _timer;
    private double _target;
    private bool _running;

    private SmoothScroll(ScrollViewer viewer) => _viewer = viewer;

    private void ScrollBy(double pixels, double scrollable)
    {
        if (!_running) _target = _viewer.Offset.Y;
        // Never let stacked notches run more than a screen ahead of the page.
        var y = _viewer.Offset.Y;
        _target = Math.Clamp(_target + pixels, Math.Max(0, y - _viewer.Viewport.Height), Math.Min(scrollable, y + _viewer.Viewport.Height));
        if (_running) return;
        _running = true;
        _clock.Restart();
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Render, (_, _) => Tick());
        _timer.Start();
    }

    private void Tick()
    {
        var dt = Math.Min(_clock.Elapsed.TotalSeconds, 0.05);
        _clock.Restart();
        var y = _viewer.Offset.Y;
        var gap = _target - y;
        if (Math.Abs(gap) < 0.5) { _viewer.Offset = _viewer.Offset.WithY(_target); Stop(); return; }
        var step = gap * (1 - Math.Exp(-dt / Tau));
        if (Math.Abs(step) < 0.5) step = Math.Sign(gap) * Math.Min(0.5, Math.Abs(gap));
        _viewer.Offset = _viewer.Offset.WithY(y + step);
    }

    private void Stop()
    {
        _running = false;
        _timer?.Stop();
    }
}
