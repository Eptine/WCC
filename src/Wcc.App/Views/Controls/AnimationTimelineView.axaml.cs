using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public partial class AnimationTimelineView : UserControl
{
    private readonly ScrollViewer _clips, _labels, _ruler;
    private readonly ScrollBar _timeScroll;
    private readonly AnimationTimelineControl _content, _ticks;
    private AnimationEditorWindowViewModel? _model;
    private double _zoom = 1, _lastViewport, _lastMin, _lastMax;
    private double? _pendingOffset;
    private int _layoutRevision;

    public AnimationTimelineView()
    {
        InitializeComponent();
        _clips = this.FindControl<ScrollViewer>("ClipScroll")!;
        _labels = this.FindControl<ScrollViewer>("LabelScroll")!;
        _ruler = this.FindControl<ScrollViewer>("RulerScroll")!;
        _timeScroll = this.FindControl<ScrollBar>("TimeScrollBar")!;
        _content = this.FindControl<AnimationTimelineControl>("Timeline")!;
        _ticks = this.FindControl<AnimationTimelineControl>("Ruler")!;
        SetMode(TimelinePointerMode.Normal);
        _clips.ScrollChanged += (_, _) => SyncScroll();
        _timeScroll.ValueChanged += (_, e) =>
        {
            if (Math.Abs(e.NewValue - _clips.Offset.X) > 0.01) _clips.Offset = _clips.Offset.WithX(e.NewValue);
        };
        AddHandler(PointerWheelChangedEvent, TimelineWheel, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => Observe(DataContext as AnimationEditorWindowViewModel);
        AttachedToVisualTree += (_, _) => Observe(DataContext as AnimationEditorWindowViewModel);
        DetachedFromVisualTree += (_, _) => Observe(null);
    }

    public AnimationEditorTimelineLane? LaneAt(Point point)
    {
        var inScroll = this.TranslatePoint(point, _clips);
        if (_model is null || inScroll is not { } p || p.Y < 0 || p.Y >= _clips.Viewport.Height) return null;
        var index = (int)Math.Floor((p.Y + _clips.Offset.Y) / AnimationTimelineControl.LaneHeight);
        return index >= 0 && index < _model.TimelineLanes.Count ? _model.TimelineLanes[index] : null;
    }

    private void Observe(AnimationEditorWindowViewModel? next)
    {
        if (ReferenceEquals(_model, next)) return;
        if (_model is not null) { _model.PropertyChanged -= Changed; _model.Preview.PropertyChanged -= PreviewChanged; }
        _layoutRevision++;
        _model = next;
        _lastViewport = 0;
        _pendingOffset = null;
        if (next is null) return;
        next.PropertyChanged += Changed;
        next.Preview.PropertyChanged += PreviewChanged;
        UpdatePlayButton();
        RefreshAxis();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AnimationEditorWindowViewModel.TimelineLanes))
            RefreshAxis(force: true);
        else if (e.PropertyName is nameof(AnimationEditorWindowViewModel.MinimumMs) or nameof(AnimationEditorWindowViewModel.MaximumMs))
            RefreshAxis();
    }

    private void PreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsAnimationPreviewPlaying)) UpdatePlayButton();
    }

    private void UpdatePlayButton() => WccButtonIcon.SetAction(this.FindControl<Button>("PlayPause")!,
        _model?.Preview.IsAnimationPreviewPlaying == true ? WccActionIcon.Pause : WccActionIcon.Play);

    private void RefreshAxis(bool force = false, double? anchorTime = null, double? anchorX = null)
    {
        var width = _clips.Viewport.Width;
        if (_model is null || width < 1 || !double.IsFinite(width)) return;
        var min = Math.Min(_model.MinimumMs, 0);
        var max = Math.Max(_model.MaximumMs, 0);
        if (!force && width == _lastViewport && min == _lastMin && max == _lastMax) return;
        var x = anchorX ?? width / 2;
        var anchor = anchorTime ?? (_lastViewport < 1 ? 0 : _content.TimeAt((_pendingOffset ?? _clips.Offset.X) + _lastViewport / 2));
        _lastMin = min; _lastMax = max; _lastViewport = width;
        var scale = _zoom * width / 1000;
        var visibleStart = anchor - x / scale;
        var origin = Math.Min(visibleStart, min - 4 / scale);
        var offset = (visibleStart - origin) * scale;
        var extent = Math.Max(offset + width, (max - origin) * scale + 4);
        extent = Math.Max(extent, _content.SourceOrderExtent(origin, scale));
        _pendingOffset = offset;
        _content.SetAxis(origin, scale, extent);
        _ticks.SetAxis(origin, scale, extent);
        var revision = ++_layoutRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _layoutRevision) return;
            _clips.Offset = _clips.Offset.WithX(offset);
            _pendingOffset = null;
            SyncScroll();
        }, DispatcherPriority.Loaded);
    }

    private void SyncScroll()
    {
        if (_model is null) return;
        if (_clips.Viewport.Width != _lastViewport) RefreshAxis();
        _labels.Margin = new Thickness(0, 0, 0, Math.Max(0, _clips.Bounds.Height - _clips.Viewport.Height));
        _ruler.Margin = new Thickness(0, 0, Math.Max(0, _clips.Bounds.Width - _clips.Viewport.Width), 0);
        _timeScroll.Margin = new Thickness(_clips.Bounds.X, 0, _ruler.Margin.Right, 0);
        _timeScroll.Maximum = Math.Max(0, _clips.Extent.Width - _clips.Viewport.Width);
        _timeScroll.ViewportSize = _timeScroll.LargeChange = _clips.Viewport.Width;
        _timeScroll.SmallChange = AnimationTimelineControl.LaneHeight;
        _timeScroll.Value = _clips.Offset.X;
        _timeScroll.IsVisible = _timeScroll.Maximum > 0.5;
        _labels.Offset = new Vector(0, _clips.Offset.Y);
        _ruler.Offset = new Vector(_clips.Offset.X, 0);
        _content.SetVisibleRange(_clips.Offset.X, _clips.Viewport.Width);
        _ticks.SetVisibleRange(_clips.Offset.X, _clips.Viewport.Width);
    }

    private void TimelineWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_model is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Delta.Y == 0) return;
            var x = Math.Clamp(e.GetPosition(_clips).X, 0, _clips.Viewport.Width);
            var time = _content.TimeAt((_pendingOffset ?? _clips.Offset.X) + x);
            _zoom = Math.Clamp(_zoom * Math.Pow(1.25, e.Delta.Y), 0.015625, 16);
            RefreshAxis(true, time, x);
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) || e.Delta.X != 0 && e.Delta.Y == 0)
        {
            var delta = e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X;
            _clips.Offset = _clips.Offset.WithX(_clips.Offset.X - delta * AnimationTimelineControl.LaneHeight);
        }
        else _clips.Offset = _clips.Offset.WithY(_clips.Offset.Y - e.Delta.Y * AnimationTimelineControl.LaneHeight);
        e.Handled = true;
    }

    private void SetMode(TimelinePointerMode mode)
    {
        _content.Mode = mode;
        this.FindControl<Button>("NormalMode")!.Classes.Set("modeActive", mode == TimelinePointerMode.Normal);
        this.FindControl<Button>("BoxMode")!.Classes.Set("modeActive", mode == TimelinePointerMode.Box);
    }

    private void NormalClicked(object? sender, RoutedEventArgs e) => SetMode(TimelinePointerMode.Normal);
    private void BoxClicked(object? sender, RoutedEventArgs e) => SetMode(TimelinePointerMode.Box);
    private void MagnetClicked(object? sender, RoutedEventArgs e) => _content.MagnetEnabled = sender is ToggleButton { IsChecked: true };
    private void CentreClicked(object? sender, RoutedEventArgs e) => RefreshAxis(true, 0, _clips.Viewport.Width / 2);
    private void RestartClicked(object? sender, RoutedEventArgs e) => _model?.Preview.RestartAnimationPreview();
    private void PreviousClicked(object? sender, RoutedEventArgs e) => _model?.Preview.StepAnimationPreviewPrevious();
    private void PlayClicked(object? sender, RoutedEventArgs e) => _model?.Preview.ToggleAnimationPreviewPlayback();
    private void NextClicked(object? sender, RoutedEventArgs e) => _model?.Preview.StepAnimationPreviewNext();
    private AnimationEditorWindow? Editor => TopLevel.GetTopLevel(this) as AnimationEditorWindow;
    private void AddTrackClicked(object? sender, RoutedEventArgs e) => Editor?.AddEmptyTrackClicked(sender, e);
    private void ImportTrackClicked(object? sender, RoutedEventArgs e) => Editor?.ImportTrackMediaClicked(sender, e);
    private void CreateVariationClicked(object? sender, RoutedEventArgs e) => Editor?.OpenVariation();
    private void ToggleTrackClicked(object? sender, RoutedEventArgs e) => Editor?.ToggleTrackPreviewClicked(sender, e);
    private void TrackSettingsClicked(object? sender, RoutedEventArgs e) => Editor?.EditTrackSettingsClicked(sender, e);
    private void ToggleVariationsClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AnimationEditorTimelineLane lane }) _model?.ToggleVariationRows(lane);
    }

    private void VariationRowClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: AnimationEditorTimelineLane lane } control) return;
        if (lane.Clips.Count > 0) _model?.SelectVariationLane(lane);
        else if (lane.IsAnimationConditionGroup) _model?.ShowStatus(lane.SourceDetails);
        else PropertyRowClicked(control, e);
    }

    private void PropertyRowClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: AnimationEditorTimelineLane lane } control) return;
        if (lane.CanAuthorVariationSettings) Editor?.OpenVariationSettings(lane);
        else if (lane.VariationProperties.Count == 1) Editor?.OpenPropertyCase(lane, lane.VariationProperties[0]);
        else Editor?.OpenTimelineMenu(control, lane);
    }

    private void TrackContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: AnimationEditorTimelineLane lane } control) return;
        e.Handled = true;
        Editor?.OpenTimelineMenu(control, lane);
    }
}
