using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using System.Linq;

namespace Wcc.App.Views;

public partial class EventNodeGraphWindow
{
    private IPointer? _panPointer;
    private Point _panStart;
    private Point _panWorldStart;
    private Vector CanvasOrigin => new(_model?.CanvasLeft ?? 0, _model?.CanvasTop ?? 0);

    private void EnableCanvasPanning()
    {
        EventGraphScroll.AddHandler(PointerPressedEvent, PanPressed, RoutingStrategies.Tunnel);
        EventGraphScroll.AddHandler(PointerMovedEvent, PanMoved, RoutingStrategies.Tunnel);
        EventGraphScroll.AddHandler(PointerReleasedEvent, PanReleased, RoutingStrategies.Tunnel);
        EventGraphScroll.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer == _panPointer && e.Pointer.Captured != EventGraphScroll) EndPan();
        };
        ToolTip.SetTip(EventGraphZoomLabel, "Drag with the middle mouse button to pan. Use Ctrl+wheel to zoom at the pointer.");
    }

    private Point ViewportWorldOrigin => _model is { } model
        ? new(model.CanvasLeft + EventGraphScroll.Offset.X / model.Zoom, model.CanvasTop + EventGraphScroll.Offset.Y / model.Zoom)
        : default;

    private void PanPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_model is null || _panPointer is not null || _dragNode is not null || _dragRegion is not null ||
            e.GetCurrentPoint(EventGraphScroll).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed ||
            e.Source is Visual v && (v is ScrollBar || v.GetVisualAncestors().OfType<ScrollBar>().Any())) return;
        _panStart = e.GetPosition(EventGraphScroll);
        _panWorldStart = ViewportWorldOrigin;
        _panPointer = e.Pointer;
        e.Pointer.Capture(EventGraphScroll);
        EventGraphScroll.Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Handled = true;
    }

    private void PanMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _panPointer || _model is not { } model) return;
        MoveViewportTo(_panWorldStart - (e.GetPosition(EventGraphScroll) - _panStart) / model.Zoom);
        e.Handled = true;
    }

    private void PanReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _panPointer || e.GetCurrentPoint(EventGraphScroll).Properties.IsMiddleButtonPressed) return;
        EndPan();
        e.Handled = true;
    }

    private void EndPan()
    {
        var pointer = _panPointer;
        _panPointer = null;
        if (pointer?.Captured == EventGraphScroll) pointer.Capture(null);
        EventGraphScroll.ClearValue(CursorProperty);
    }

    private void MoveViewportTo(Point world)
    {
        if (_model is not { } model) return;
        var viewport = EventGraphScroll.Viewport;
        if (model.EnsureCanvasViewport(world.X, world.Y, viewport.Width / model.Zoom, viewport.Height / model.Zoom))
            EventGraphScroll.UpdateLayout(); // The presenter must have its new extent before it accepts the offset.
        EventGraphScroll.Offset = new((world.X - model.CanvasLeft) * model.Zoom, (world.Y - model.CanvasTop) * model.Zoom);
    }

    private void ZoomAt(Point viewportPoint, double factor)
    {
        if (_model is not { } model) return;
        EndPan();
        var pointerOffset = new Vector(viewportPoint.X, viewportPoint.Y);
        var anchor = ViewportWorldOrigin + pointerOffset / model.Zoom;
        var before = model.Zoom;
        model.Zoom *= factor;
        if (before == model.Zoom) return;
        EventGraphScroll.UpdateLayout();
        MoveViewportTo(anchor - pointerOffset / model.Zoom);
    }
}
