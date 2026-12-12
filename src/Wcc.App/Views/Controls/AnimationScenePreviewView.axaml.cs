using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Wcc.App.ViewModels;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;

namespace Wcc.App.Views.Controls;

public sealed class AnimationPreviewDragEventArgs(double deltaX, double deltaY) : EventArgs
{
    public double DeltaX { get; } = deltaX;
    public double DeltaY { get; } = deltaY;
}

public sealed class AnimationLayerSelectionEventArgs(AnimationPreviewLayerVm layer) : CancelEventArgs
{
    public AnimationPreviewLayerVm Layer { get; } = layer;
}

public sealed class AnimationMoveStartingEventArgs : EventArgs
{
    public UnitAnimationPreviewFrame? Frame { get; set; }
}

public partial class AnimationScenePreviewView : UserControl
{
    private readonly Border _scene;
    private readonly Grid _transport;
    private readonly AnimationSceneCanvas _content;
    private readonly TextBlock _zoomLabel;
    private readonly TextBlock _layerDetails;
    private Point? _dragStart;
    private UnitAnimationPreviewFrame? _movingFrame;
    private Point? _panStart;
    private Vector _panAtStart;
    private IPointer? _capturedPointer;
    private bool _spaceDown;
    public event EventHandler<AnimationMoveStartingEventArgs>? MoveStarting;
    public event EventHandler<AnimationPreviewDragEventArgs>? MoveCompleted;
    public event EventHandler<AnimationLayerSelectionEventArgs>? LayerSelected;
    public bool ShowsImageOutlines => _content.ShowImageOutlines;
    public bool CanMoveSelection { get; set; }
    public bool ShowTransport { get => _transport.IsVisible; set => _transport.IsVisible = value; }
    public void ClearLayerHighlight() => _content.SelectLayer(null);

    public AnimationScenePreviewView()
    {
        InitializeComponent();
        _scene = this.FindControl<Border>("SceneCanvas")!;
        _transport = this.FindControl<Grid>("Transport")!;
        _zoomLabel = this.FindControl<TextBlock>("ZoomLabel")!;
        _content = this.FindControl<AnimationSceneCanvas>("SceneContent")!;
        _layerDetails = this.FindControl<TextBlock>("LayerDetails")!;
        _content.PropertyChanged += (_, args) =>
        {
            if (args.Property == AnimationSceneCanvas.ShowImageOutlinesProperty && !_content.ShowImageOutlines)
                _layerDetails.IsVisible = false;
        };
        _content.ZoomChanged += (_, _) => _zoomLabel.Text = $"{ZoomRatio * 100:0.#}%";
        _scene.AddHandler(PointerPressedEvent, ScenePressed);
        _scene.AddHandler(PointerMovedEvent, SceneMoved);
        _scene.AddHandler(PointerReleasedEvent, SceneReleased);
        _scene.AddHandler(PointerCaptureLostEvent, SceneCaptureLost);
        _scene.AddHandler(PointerWheelChangedEvent, SceneWheelChanged);
        _scene.KeyDown += SceneKeyDown;
        _scene.KeyUp += SceneKeyUp;
        _scene.LostFocus += (_, _) => _spaceDown = false;
    }

    /// <summary>Actual display pixels per source pixel, independent of viewport size.</summary>
    public double ZoomRatio => _content.Zoom;

    public void ZoomBy(double factor) => SetZoom(ZoomRatio * factor);

    public void FitToViewport()
    {
        FinishGesture();
        _content.FitToViewport();
    }

    private void SetZoom(double value, Point? anchor = null)
    {
        if (!double.IsFinite(value)) return;
        FinishGesture();
        var next = Math.Clamp(value, 0.001, 16);
        var centre = new Point(_scene.Bounds.Width / 2, _scene.Bounds.Height / 2);
        var relativeAnchor = (anchor ?? centre) - centre;
        var pan = relativeAnchor - (relativeAnchor - _content.Pan) * (next / ZoomRatio);
        _content.SetViewport(next, pan);
    }

    private void ScenePressed(object? sender, PointerPressedEventArgs e)
    {
        var properties = e.GetCurrentPoint(_scene).Properties;
        _scene.Focus();
        if (properties.IsMiddleButtonPressed || properties.IsLeftButtonPressed && _spaceDown)
        {
            _panStart = e.GetPosition(_scene);
            _panAtStart = _content.Pan;
            _content.SetViewport(ZoomRatio, _panAtStart);
            _capturedPointer = e.Pointer;
            e.Pointer.Capture(_scene);
            e.Handled = true;
            return;
        }
        if (!properties.IsLeftButtonPressed) return;
        if (_content.ShowImageOutlines || LayerSelected is not null)
        {
            var next = (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt)) != 0;
            var layer = _content.HitLayer(e.GetPosition(_content), next);
            if (layer is not null)
            {
                e.Handled = true;
                if (LayerSelected is { } select)
                {
                    var choice = new AnimationLayerSelectionEventArgs(layer);
                    select(this, choice);
                    if (choice.Cancel) return;
                }
                else
                {
                    if (DataContext is MainWindowViewModel { IsAnimationPreviewPlaying: true } preview) preview.ToggleAnimationPreviewPlayback();
                    _layerDetails.Text = layer.Description;
                    _layerDetails.IsVisible = true;
                }
                _content.SelectLayer(layer);
            }
            else if (_content.ShowImageOutlines || next) return;
        }
        if (!CanMoveSelection) return;
        var starting = new AnimationMoveStartingEventArgs();
        MoveStarting?.Invoke(this, starting);
        if (starting.Frame is null) return;
        _movingFrame = starting.Frame;
        _dragStart = e.GetPosition(_scene);
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(_scene);
        e.Handled = true;
    }

    private void SceneMoved(object? sender, PointerEventArgs e)
    {
        if (_capturedPointer != e.Pointer) return;
        if (_dragStart is { } drag)
        {
            var point = e.GetPosition(_scene);
            _content.SetFrameDrag(_movingFrame, IsDrag(drag, point) ? PixelDelta(drag, point) : default);
            e.Handled = true;
            return;
        }
        if (_panStart is not { } start) return;
        _content.SetViewport(ZoomRatio, _panAtStart + (e.GetPosition(_scene) - start));
        e.Handled = true;
    }

    private void SceneReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_capturedPointer != e.Pointer) return;
        if (_panStart is not null)
        {
            FinishGesture();
            e.Handled = true;
            return;
        }
        if (_dragStart is not { } start) return;
        var point = e.GetPosition(_scene);
        var delta = PixelDelta(start, point);
        FinishGesture();
        if (CanMoveSelection && delta != default && IsDrag(start, point))
        {
            // Keep the drop under the pointer when the edit rebuilds the preview scene.
            _content.SetViewport(ZoomRatio, _content.Pan);
            MoveCompleted?.Invoke(this, new(delta.X, delta.Y));
        }
        e.Handled = true;
    }

    private static bool IsDrag(Point start, Point end)
    {
        var delta = end - start;
        return delta.X * delta.X + delta.Y * delta.Y >= 9;
    }

    private Vector PixelDelta(Point start, Point end) =>
        new(Math.Round((end.X - start.X) / ZoomRatio, MidpointRounding.AwayFromZero),
            Math.Round((end.Y - start.Y) / ZoomRatio, MidpointRounding.AwayFromZero));

    private void FinishGesture()
    {
        _dragStart = null;
        _movingFrame = null;
        _content.SetFrameDrag(null, default);
        _panStart = null;
        var captured = _capturedPointer;
        _capturedPointer = null;
        captured?.Capture(null);
    }

    private void SceneCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _capturedPointer = null;
        FinishGesture();
    }

    private void SceneWheelChanged(object? sender, PointerWheelEventArgs e)
    { SetZoom(ZoomRatio * Math.Pow(1.2, e.Delta.Y), e.GetPosition(_scene)); e.Handled = true; }

    private void SceneKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _dragStart.HasValue) { FinishGesture(); e.Handled = true; }
        else if (e.Key == Key.Space) { _spaceDown = true; e.Handled = true; }
    }

    private void SceneKeyUp(object? sender, KeyEventArgs e)
    { if (e.Key == Key.Space) { _spaceDown = false; e.Handled = true; } }

    private void ZoomOutClicked(object? sender, RoutedEventArgs e) => ZoomBy(1 / 1.2);
    private void ZoomInClicked(object? sender, RoutedEventArgs e) => ZoomBy(1.2);
    private void FitClicked(object? sender, RoutedEventArgs e) => FitToViewport();
    private void ActualSizeClicked(object? sender, RoutedEventArgs e)
    { FinishGesture(); _content.SetViewport(1, default); }

    private void RestartClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is MainWindowViewModel model) model.RestartAnimationPreview(); }
    private void NextMatchingTakeClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is MainWindowViewModel model) model.NextAnimationPreviewTake(); }
    private void PreviousClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is MainWindowViewModel model) model.StepAnimationPreviewPrevious(); }
    private void PlayClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is MainWindowViewModel model) model.ToggleAnimationPreviewPlayback(); }
    private void NextClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is MainWindowViewModel model) model.StepAnimationPreviewNext(); }
}
