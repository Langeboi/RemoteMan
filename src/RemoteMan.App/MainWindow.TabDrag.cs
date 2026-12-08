using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using RemoteMan.App.ViewModels;

namespace RemoteMan.App;

/// <summary>
/// Reordering session tabs by dragging them along the tab strip (or onto the other pane's strip in split view).
/// No OLE drag and drop: the dragged tab captures the mouse and an accent line shows where it lands, so nothing
/// reaches the RDP control underneath and file drops into RDP sessions work as before.
/// </summary>
public partial class MainWindow
{
    private Point _tabPressAt;
    private ListBoxItem? _tabPressed;
    private ListBoxItem? _tabDragged;
    private TabDropAdorner? _tabDropLine;
    private (int Pane, int Index)? _tabDropAt;

    private void OnTabStripMouseDown(object sender, MouseButtonEventArgs e)
    {
        _tabPressed = null;
        // The close button keeps its click; only the tab itself starts a drag.
        if (e.OriginalSource is not DependencyObject src || FindUp<ButtonBase>(src) is not null) return;
        if (FindUp<ListBoxItem>(src) is not { DataContext: SessionViewModel { IsPinned: false } } item) return;
        _tabPressed = item;
        _tabPressAt = e.GetPosition(this);
    }

    private void OnTabStripMouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDragged is not null) { TrackTabDrag(e); return; }
        if (_tabPressed is null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { _tabPressed = null; return; }
        var d = e.GetPosition(this) - _tabPressAt;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        StartTabDrag(_tabPressed);
        TrackTabDrag(e);
    }

    private void StartTabDrag(ListBoxItem item)
    {
        _tabPressed = null;
        _tabDragged = item;
        // Capturing the tab rather than the strip: a captured ListBox would select every tab the mouse passes over.
        item.PreviewMouseLeftButtonUp += OnTabDragUp;
        item.LostMouseCapture += OnTabDragLost;
        PreviewKeyDown += OnTabDragKey;
        if (!item.CaptureMouse()) { EndTabDrag(apply: false); return; }
        item.Opacity = 0.55;
    }

    private void TrackTabDrag(MouseEventArgs e)
    {
        var drop = TabDropTarget(e);
        if (drop is { } at && _tabDragged?.DataContext is SessionViewModel s && s.Pane == at.Pane)
        {
            // Dropping a tab next to itself changes nothing: no line.
            var from = (at.Pane == 0 ? _vm.LeftSessions : _vm.RightSessions).IndexOf(s);
            if (at.Index == from || at.Index == from + 1) drop = null;
        }
        _tabDropAt = drop;
        ShowTabDropLine(drop);
    }

    private void OnTabDragUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        EndTabDrag(apply: true);
    }

    private void OnTabDragLost(object sender, MouseEventArgs e) => EndTabDrag(apply: false);

    private void OnTabDragKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        EndTabDrag(apply: false);
    }

    private void EndTabDrag(bool apply)
    {
        if (_tabDragged is not { } item) return;
        _tabDragged = null;
        item.PreviewMouseLeftButtonUp -= OnTabDragUp;
        item.LostMouseCapture -= OnTabDragLost;
        PreviewKeyDown -= OnTabDragKey;
        item.Opacity = 1;
        if (item.IsMouseCaptured) item.ReleaseMouseCapture();
        ShowTabDropLine(null);
        var drop = _tabDropAt;
        _tabDropAt = null;
        if (apply && drop is { } at && item.DataContext is SessionViewModel s) _vm.MoveTab(s, at.Pane, at.Index);
    }

    /// <summary>The pane and slot under the mouse: before the first tab whose middle is right of it, else at the end.</summary>
    private (int Pane, int Index)? TabDropTarget(MouseEventArgs e)
    {
        foreach (var (strip, pane) in new[] { (LeftTabs, 0), (RightTabs, 1) })
        {
            if (!strip.IsVisible) continue;
            var p = e.GetPosition(strip);
            // A little slack above and below, so a drag that wanders off the strip still lands.
            if (p.X < 0 || p.X > strip.ActualWidth || p.Y < -12 || p.Y > strip.ActualHeight + 12) continue;
            var list = pane == 0 ? _vm.LeftSessions : _vm.RightSessions;
            var index = list.Count;
            for (var i = 0; i < list.Count; i++)
            {
                if (strip.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement c) continue;
                var left = c.TranslatePoint(new Point(0, 0), strip).X;
                if (p.X < left + c.ActualWidth / 2) { index = i; break; }
            }
            // The pinned Dashboard stays first.
            var pinned = list.TakeWhile(t => t.IsPinned).Count();
            return (pane, Math.Max(index, pinned));
        }
        return null;
    }

    private void ShowTabDropLine((int Pane, int Index)? drop)
    {
        if (drop is not { } at)
        {
            if (_tabDropLine is not null) AdornerLayer.GetAdornerLayer(_tabDropLine.AdornedElement)?.Remove(_tabDropLine);
            _tabDropLine = null;
            return;
        }
        var strip = at.Pane == 0 ? LeftTabs : RightTabs;
        var list = at.Pane == 0 ? _vm.LeftSessions : _vm.RightSessions;
        double x = 0;
        if (at.Index < list.Count && strip.ItemContainerGenerator.ContainerFromIndex(at.Index) is FrameworkElement next)
            x = next.TranslatePoint(new Point(0, 0), strip).X;
        else if (list.Count > 0 && strip.ItemContainerGenerator.ContainerFromIndex(list.Count - 1) is FrameworkElement last)
            x = last.TranslatePoint(new Point(last.ActualWidth, 0), strip).X;

        if (_tabDropLine is not null && _tabDropLine.AdornedElement != strip)
        {
            AdornerLayer.GetAdornerLayer(_tabDropLine.AdornedElement)?.Remove(_tabDropLine);
            _tabDropLine = null;
        }
        if (_tabDropLine is null)
        {
            if (AdornerLayer.GetAdornerLayer(strip) is not { } layer) return;
            _tabDropLine = new TabDropAdorner(strip, (Brush)FindResource("Accent"));
            layer.Add(_tabDropLine);
        }
        _tabDropLine.MoveTo(x);
    }

    private static T? FindUp<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    /// <summary>The drop indicator: a 2px accent line between two tabs, with small caps top and bottom.</summary>
    private sealed class TabDropAdorner : Adorner
    {
        private readonly Brush _brush;
        private double _x = double.NaN;

        public TabDropAdorner(UIElement strip, Brush brush) : base(strip)
        {
            _brush = brush;
            IsHitTestVisible = false;
        }

        public void MoveTo(double x)
        {
            if (Math.Abs(x - _x) < 0.5) return;
            _x = x;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var h = ((FrameworkElement)AdornedElement).ActualHeight;
            var x = Math.Max(1, _x);
            dc.DrawRectangle(_brush, null, new Rect(x - 1, 2, 2, Math.Max(0, h - 4)));
            dc.DrawRectangle(_brush, null, new Rect(x - 4, 2, 8, 2));
            dc.DrawRectangle(_brush, null, new Rect(x - 4, h - 4, 8, 2));
        }
    }
}
