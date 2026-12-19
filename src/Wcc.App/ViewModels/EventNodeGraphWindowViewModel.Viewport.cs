using System;

namespace Wcc.App.ViewModels;

public sealed partial class EventNodeGraphWindowViewModel
{
    // The tiles and routes keep their world coordinates. Only the scrollable
    // surface grows when the user drags past an edge or zooms out.
    public double CanvasLeft { get; private set; }
    public double CanvasTop { get; private set; }
    private double _expandedRight;
    private double _expandedBottom;

    public bool EnsureCanvasViewport(double left, double top, double width, double height)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top) || !double.IsFinite(width) || !double.IsFinite(height) ||
            width <= 0 || height <= 0) return false;
        var newLeft = left < CanvasLeft ? Math.Floor(left - width) : CanvasLeft;
        var newTop = top < CanvasTop ? Math.Floor(top - height) : CanvasTop;
        var right = left + width > CanvasLeft + CanvasWidth ? Math.Ceiling(left + 2 * width) : _expandedRight;
        var bottom = top + height > CanvasTop + CanvasHeight ? Math.Ceiling(top + 2 * height) : _expandedBottom;
        if (!double.IsFinite(right - newLeft) || !double.IsFinite(bottom - newTop) ||
            newLeft == CanvasLeft && newTop == CanvasTop && right == _expandedRight && bottom == _expandedBottom) return false;
        CanvasLeft = newLeft; CanvasTop = newTop;
        _expandedRight = right; _expandedBottom = bottom;
        OnPropertyChanged(nameof(CanvasWidth)); OnPropertyChanged(nameof(CanvasHeight));
        GeometryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void ResetCanvasViewport() =>
        (CanvasLeft, CanvasTop, _expandedRight, _expandedBottom) = (0, 0, 0, 0);

    internal double ClampX(double x) => double.IsFinite(x) ? Math.Clamp(x, CanvasLeft, GeometryCoordinateLimit) : 0;
    internal double ClampY(double y) => double.IsFinite(y) ? Math.Clamp(y, CanvasTop, GeometryCoordinateLimit) : 0;
}
