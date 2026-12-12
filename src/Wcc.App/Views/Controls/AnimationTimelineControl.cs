using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Wcc.App.ViewModels;

namespace Wcc.App.Views.Controls;

public enum TimelinePointerMode { Normal, Box }

/// <summary>Paints the clip rows or ruler in the shared source-time coordinates.</summary>
public sealed class AnimationTimelineControl : Control
{
    public const double LaneHeight = 38;
    private const double SourceCardWidth = 112, SourceCaptionWidth = 83;
    public TimelinePointerMode Mode { get; set; }
    public bool MagnetEnabled { get; set; }
    public bool RulerOnly { get; set; }
    private double _axisStart, _scale = 0.7, _visibleLeft, _visibleWidth = 800;
    private Point _pressPoint, _pointer;
    private bool _collapseOnClick, _crossedThreshold, _addBox;
    private AnimationTimelineMove? _move;
    private double _originalStart;
    private static readonly IBrush BackgroundBrush = Brush("#171B22"), LaneBrush = Brush("#222833"),
        FrameBrush = Brush("#3A5C70"), SoundBrush = Brush("#7C5A35"), PresetBrush = Brush("#535079"), SelectedBrush = Brush("#D9BF85"),
        TextBrush = Brush("#E0E3E8"), MutedBrush = Brush("#9EA8B5"), GroupBrush = Brush("#A899DE"),
        ActiveRowBrush = Brush("#25473F"), ChildRowBrush = Brush("#242B35"), ActiveClipBrush = Brush("#38695C");
    private readonly List<(AnimationEditorTimelineClip Clip, Rect Rect)> _hits = [];
    private readonly List<(AnimationEditorTimelineClip Clip, Rect Bounds)> _groupHits = [];
    private AnimationEditorWindowViewModel? _model;
    private DragKind _drag;
    private AnimationEditorTimelineClip? _dragClip;
    private double _dragStartX, _originalDuration, _ghostDuration, _ghostStart;
    private bool _resizeFromLeft;
    private string? _dragSource;
    private enum DragKind { None, Scrub, Resize, Move, Box }

    public AnimationTimelineControl()
    {
        Focusable = true;
        ClipToBounds = true;

        DataContextChanged += (_, _) => BindModel();
        ContextRequested += TimelineContextRequested;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    { base.OnAttachedToVisualTree(e); BindModel(); }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    { UnbindModel(); base.OnDetachedFromVisualTree(e); }

    private void BindModel()
    {
        UnbindModel();
        _model = DataContext as AnimationEditorWindowViewModel;
        if (_model is not null)
        {
            _model.PropertyChanged += ModelChanged;
            _model.Preview.PropertyChanged += PreviewChanged;
        }
        UpdateLaneHeight();
        InvalidateVisual();
    }

    private void UnbindModel()
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= ModelChanged;
            _model.Preview.PropertyChanged -= PreviewChanged;
        }
        _model = null;
        _drag = DragKind.None;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AnimationEditorWindowViewModel.TimelineLanes))
            UpdateLaneHeight();
        if (e.PropertyName is nameof(AnimationEditorWindowViewModel.SelectedTimelineClips) or nameof(AnimationEditorWindowViewModel.SelectedClip) or nameof(AnimationEditorWindowViewModel.TimelineLanes)) InvalidateVisual();
    }

    private void UpdateLaneHeight() =>
        MinHeight = RulerOnly ? 26 : Math.Max(1, _model?.TimelineLanes.Count ?? 1) * LaneHeight;

    private void PreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.AnimationPreviewPositionMs) or
            nameof(MainWindowViewModel.AnimationPreviewMaximumMs) or nameof(MainWindowViewModel.AnimationPreviewMinimumMs))
            InvalidateVisual();
    }

    internal void SetAxis(double start, double scale, double width)
    {
        _axisStart = start; _scale = scale; Width = width;
        InvalidateVisual();
    }
    internal void SetVisibleRange(double left, double width)
    {
        if (_visibleLeft == left && _visibleWidth == width) return;
        _visibleLeft = left; _visibleWidth = width;
        InvalidateVisual();
    }
    internal double XAt(double time) => (time - _axisStart) * _scale;
    internal double TimeAt(double x) => _axisStart + x / _scale;

    private static double SourceOrderLeft(AnimationEditorTimelineLane lane, double origin, double scale, double untimedLeft)
    {
        var timedEnd = lane.Clips.Max(clip => clip.EndTimeMs ?? clip.StartTimeMs);
        return timedEnd.HasValue ? (timedEnd.Value - origin) * scale + 10 : untimedLeft;
    }

    internal double SourceOrderExtent(double origin, double scale)
    {
        var width = 0d;
        if (_model is null) return width;
        foreach (var lane in _model.TimelineLanes.Where(row => row.IsVariationChild))
        {
            var count = lane.Clips.Count(clip => !clip.StartTimeMs.HasValue);
            if (count > 0) width = Math.Max(width, SourceOrderLeft(lane, origin, scale, 0) + SourceCaptionWidth + count * SourceCardWidth);
        }
        return width;
    }

    private AnimationEditorTimelineLane? LaneAt(Point point)
    {
        var row = (int)Math.Floor(point.Y / LaneHeight);
        return !RulerOnly && _model is not null && row >= 0 && row < _model.TimelineLanes.Count ? _model.TimelineLanes[row] : null;
    }

    private static IBrush RowBrush(AnimationEditorTimelineLane lane) => lane.IsVariationChild
        ? (lane.IsVariationActive ? ActiveRowBrush : ChildRowBrush) : LaneBrush;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _hits.Clear();
        _groupHits.Clear();
        var visible = new Rect(_visibleLeft, 0, Math.Max(1, _visibleWidth), Bounds.Height);
        context.FillRectangle(BackgroundBrush, visible);
        if (_model is null) return;
        if (!RulerOnly)
            for (var row = 0; row < _model.TimelineLanes.Count; row++)
                context.FillRectangle(RowBrush(_model.TimelineLanes[row]), new Rect(visible.X, row * LaneHeight, visible.Width, LaneHeight - 1));
        var tick = NiceTick(78 / _scale);
        for (var time = Math.Floor(TimeAt(visible.Left) / tick) * tick; time <= TimeAt(visible.Right); time += tick)
        {
            var x = XAt(time);
            context.DrawLine(new Pen(time == 0 ? MutedBrush : Brush("#35404F")), new(x, RulerOnly ? 18 : 0), new(x, Bounds.Height));
            if (RulerOnly) DrawText(context, time.ToString("0", CultureInfo.InvariantCulture) + " ms", new(x + 3, 3), 78, 10, MutedBrush);
        }
        for (var laneIndex = 0; !RulerOnly && laneIndex < _model.TimelineLanes.Count; laneIndex++)
        {
            var lane = _model.TimelineLanes[laneIndex];
            var y = laneIndex * LaneHeight;
            var groups = new Dictionary<(int, string), (Rect Bounds, int Count, bool Selected)>();
            var unresolved = 0;
            var sourceCardCount = lane.IsVariationChild ? lane.Clips.Count(clip => !clip.StartTimeMs.HasValue) : 0;
            var hasSourceCards = sourceCardCount > 0;
            var detailRow = lane.IsVariationChild && lane.Clips.Count == 0 && (lane.VariationProperties.Count > 0 || lane.IsAnimationConditionGroup);
            // A row with no known times reads from the viewport's left edge. Wide rows
            // can still scroll until their final source card is visible.
            var shelfWidth = SourceCaptionWidth + sourceCardCount * SourceCardWidth;
            var untimedLeft = Math.Clamp(visible.Left, 0, Math.Max(0, Bounds.Width - shelfWidth));
            var sourceLeft = hasSourceCards ? SourceOrderLeft(lane, _axisStart, _scale, untimedLeft) : 0;
            if (hasSourceCards)
            {
                var shelf = new Rect(sourceLeft, y, Math.Max(0, visible.Right - sourceLeft), LaneHeight - 1);
                context.FillRectangle(RowBrush(lane), shelf);
                DrawText(context, "Source order", new(sourceLeft + 5, y + 12), SourceCaptionWidth - 8, 11, MutedBrush);
            }
            if (detailRow)
            {
                context.FillRectangle(RowBrush(lane), new Rect(visible.X, y, visible.Width, LaneHeight - 1));
                var summary = lane.IsAnimationConditionGroup ? lane.SourceDetails.ReplaceLineEndings(" ") :
                    string.Join("    ·    ", lane.VariationProperties.Select(field => field.Describe(lane.IsVariationActive)));
                DrawText(context, summary,
                    new(visible.X + 12, y + 11), visible.Width - 16, 12, TextBrush);
            }
            foreach (var clip in lane.Clips)
            {
                var isDragging = _drag == DragKind.Resize && _dragClip?.Key == clip.Key;
                var duration = isDragging ? _ghostDuration : clip.DurationMs;
                var anchored = clip.CanResize && _model.Document.IsAnchoredLeadInFrame(clip.FrameOrdinal);
                var start = isDragging && anchored ? clip.EndTimeMs - _ghostDuration : clip.StartTimeMs;
                var sourceOnly = hasSourceCards && !start.HasValue;
                var left = start.HasValue ? XAt(start.Value) : sourceOnly
                    ? sourceLeft + SourceCaptionWidth + unresolved++ * SourceCardWidth : XAt(0) + unresolved++ * 100;
                var width = sourceOnly ? SourceCardWidth - 5 : duration.HasValue ? Math.Max(2, duration.Value * _scale - 1) : clip.IsSound ? 3 : 94;
                var rect = new Rect(left, y + 6, width, LaneHeight - 12);
                _hits.Add((clip, rect));
                var selected = _model.IsTimelineClipSelected(clip);
                if (_drag == DragKind.Move && _crossedThreshold && _move?.Positions.TryGetValue(clip.Key, out var proposed) == true)
                    rect = new Rect(XAt(proposed), rect.Y, rect.Width, rect.Height);
                if (!clip.IsSound && clip.FrameOrdinal >= 0)
                {
                    var key = (clip.FrameOrdinal, clip.Component);
                    groups[key] = groups.TryGetValue(key, out var prior)
                        ? (prior.Bounds.Union(rect), prior.Count + 1, prior.Selected && selected) : (rect, 1, selected);
                }
                if (!rect.Inflate(90).Intersects(visible)) continue;
                if (!sourceOnly && clip.IsOutsideFrame)
                {
                    // A capped authored tail is a boundary marker, not a visible
                    // image rectangle with invented playback duration.
                    context.DrawLine(new Pen(selected ? SelectedBrush : MutedBrush, selected ? 2 : 1),
                        new(left, rect.Top), new(left, rect.Bottom));
                    DrawText(context, "outside frame · " + ShortLabel(clip.Label), new(left + 5, rect.Top + 4),
                        Math.Max(20, Bounds.Width - left - 12), 10, MutedBrush);
                    continue;
                }
                var clipBrush = lane.Preset is null ? (lane.IsSound ? SoundBrush : lane.IsVariationActive ? ActiveClipBrush : FrameBrush) : (start.HasValue ? PresetBrush : LaneBrush);
                context.DrawRectangle(clipBrush,
                    new Pen(selected ? SelectedBrush : Brush("#67808E"), selected ? 2 : 1), rect, 3, 3);
                if (_drag == DragKind.Move && _crossedThreshold && _move?.InsertionEdges.Contains(clip.Key) == true)
                {
                    var edge = new Pen(SelectedBrush, 3);
                    context.DrawLine(edge, new(rect.Left, rect.Top - 4), new(rect.Left, rect.Bottom + 3));
                    context.DrawLine(edge, new(rect.Left, rect.Top - 4), new(rect.Left + 7, rect.Top - 4));
                }
                if (!sourceOnly && clip.IsSound && !duration.HasValue)
                    DrawText(context, "♪ " + clip.Label + " · length unavailable", new(rect.Right + 5, rect.Top + 4), Math.Max(20, Bounds.Width - rect.Right - 12), 10, TextBrush);
                else
                {
                    var inactivePreset = lane.Preset is not null && !start.HasValue;
                    var label = inactivePreset ? "Inactive" : ShortLabel(clip.Label);
                    var timing = duration.HasValue ? $" · {duration.Value:0} ms" : inactivePreset ? "" : " · timing unresolved";
                    DrawText(context, label + timing, new(rect.Left + 5, rect.Top + 5), Math.Max(8, rect.Width - 9), 10, TextBrush);
                    if (!sourceOnly && clip.CanResize && rect.Width >= 28)
                    {
                        var handle = anchored ? rect.Left + 3 : rect.Right - 4;
                        context.DrawLine(new Pen(SelectedBrush), new(handle, rect.Top + 5), new(handle, rect.Bottom - 5));
                    }
                }
            }
            foreach (var (key, group) in groups)
                if (group.Count > 1 && group.Bounds.Intersects(visible))
                {
                    var bounds = group.Bounds.Inflate(3);
                    var brush = group.Selected ? SelectedBrush : GroupBrush;
                    context.DrawRectangle(null, new Pen(brush, 1.5), bounds, 2, 2);
                    context.FillRectangle(brush, new Rect(bounds.Left, bounds.Top - 1, bounds.Width, 3));
                    _groupHits.Add((lane.Clips.First(clip => clip.FrameOrdinal == key.Item1 && clip.Component == key.Item2), bounds));
                }
        }
        if (_drag == DragKind.Move && _crossedThreshold && _move is { Problem: null } moving &&
            moving.Parts.Any(part => !part.ShiftClock))
        {
            var picked = moving.Selection.Select(clip => clip.Key).ToHashSet();
            foreach (var hit in _hits.Where(hit => picked.Contains(hit.Clip.Key)))
            {
                var ghost = hit.Rect.Translate(new Vector((_ghostStart - _originalStart) * _scale, 0));
                if (ghost.Intersects(visible)) context.DrawRectangle(Brush("#365FAFCB"), new Pen(Brush("#B9F3F5"), 1), ghost, 3, 3);
            }
        }
        if (_drag == DragKind.Box) context.DrawRectangle(Brush("#334A98BD"), new Pen(MutedBrush), Marquee());
        var cursor = XAt(_model.Preview.AnimationPreviewPositionMs);
        context.DrawLine(new Pen(Brush("#F08475"), 1.5), new(cursor, 0), new(cursor, Bounds.Height));
    }

    private void TimelineContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (RulerOnly || _model is null || TopLevel.GetTopLevel(this) is not AnimationEditorWindow editor) return;
        var pointer = e.TryGetPosition(this, out var point);
        var clip = pointer ? Hit(point)?.Clip : _model.SelectedClip;
        var lane = pointer ? LaneAt(point) : _model.TimelineLanes.FirstOrDefault(row => clip is not null && row.Clips.Contains(clip));
        if (lane is null) return;
        e.Handled = true;
        editor.OpenTimelineMenu(this, lane, clip);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_model is null) return;
        var pointer = e.GetCurrentPoint(this);
        if (!pointer.Properties.IsLeftButtonPressed) return;
        Focus();
        _pressPoint = _pointer = e.GetPosition(this);
        _dragStartX = _pressPoint.X;
        _collapseOnClick = _crossedThreshold = false;
        _move = null;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var pressed = Hit(_pressPoint);
        var row = LaneAt(_pressPoint);
        if (row is { IsAnimationConditionGroup: true, IsVariationChild: true, Clips.Count: 0 })
        {
            _model.ShowStatus(row.SourceDetails);
            e.Handled = true;
            return;
        }
        if (row is { IsVariationChild: true, Clips.Count: 0, VariationProperties.Count: > 0 } &&
            TopLevel.GetTopLevel(this) is AnimationEditorWindow editor)
        {
            if (row.VariationProperties.Count == 1) editor.OpenPropertyCase(row, row.VariationProperties[0]);
            else editor.OpenTimelineMenu(this, row);
            e.Handled = true;
            return;
        }
        var alreadySelected = pressed is { } item && _model.IsTimelineClipSelected(item.Clip);
        if (RulerOnly) { _drag = DragKind.Scrub; _model.Scrub(TimeAt(_pressPoint.X)); }
        else if (Mode == TimelinePointerMode.Box && (!_model.HasTimelineMultiSelection || !alreadySelected || ctrl))
        { _drag = DragKind.Box; _addBox = ctrl; }
        else if (pressed is { } hit)
        {
            var clip = hit.Clip;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _model.SelectedClip is { } anchor)
            {
                var lane = row?.Clips.Contains(anchor) == true ? row : null;
                if (lane is not null)
                {
                    var rowClips = lane.Clips.ToList();
                    var from = rowClips.IndexOf(anchor);
                    var to = rowClips.IndexOf(clip);
                    _model.SelectTimelineElements(rowClips.GetRange(Math.Min(from, to), Math.Abs(to - from) + 1));
                    e.Handled = true;
                    return;
                }
            }
            _collapseOnClick = !ctrl && alreadySelected && _model.HasTimelineMultiSelection;
            if (_collapseOnClick ? !_model.CommitSelectedFrame() : !_model.SelectTimelineElement(clip, ctrl)) return;
            if (ctrl) { e.Handled = true; return; }
            if (row?.IsVariationChild == true && !clip.StartTimeMs.HasValue)
            {
                if (_collapseOnClick) _model.SelectClip(clip);
                e.Handled = true;
                return;
            }
            _dragClip = clip;
            IReadOnlyList<AnimationEditorTimelineClip> members = _model.HasTimelineMultiSelection ? _model.SelectedTimelineClips : [clip];
            _originalStart = _ghostStart = members.Min(item => item.StartTimeMs) ?? 0;
            _originalDuration = _ghostDuration = (members.Max(item => item.EndTimeMs) ?? _originalStart) - _originalStart;
            if (clip.StartTimeMs.HasValue && (row?.IsVariationChild != true || row.IsVariationActive)) _model.Scrub(_originalStart);
            _resizeFromLeft = members.Count == 1 && clip.CanResize && _model.Document.IsAnchoredLeadInFrame(clip.FrameOrdinal) &&
                _pressPoint.X <= hit.Rect.Left + Math.Min(7, hit.Rect.Width / 3);
            _drag = members.Count == 1 && clip.CanResize && (_resizeFromLeft || _pressPoint.X >= hit.Rect.Right - Math.Min(7, hit.Rect.Width / 3))
                ? DragKind.Resize : DragKind.Move;
        }
        else if (_groupHits.LastOrDefault(group => group.Bounds.Contains(_pressPoint)) is { Clip: not null } group)
        {
            var members = _model.GetSequence(group.Clip);
            if (!_model.SelectTimelineElements(members, sequence: true)) return;
            if (row?.IsVariationChild == true && members.Any(clip => !clip.StartTimeMs.HasValue)) { e.Handled = true; return; }
            _dragClip = group.Clip;
            _originalStart = _ghostStart = members.Min(clip => clip.StartTimeMs) ?? 0;
            _originalDuration = _ghostDuration = (members.Max(clip => clip.EndTimeMs) ?? _originalStart) - _originalStart;
            _drag = DragKind.Move;
        }
        else
        {
            if (!ctrl && !_model.SelectTimelineElements([])) return;
            _drag = DragKind.Scrub;
            _model.Scrub(TimeAt(_pressPoint.X));
        }
        _dragSource = _model.Text;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_model is null) return;
        _pointer = e.GetPosition(this);
        if (_drag == DragKind.Scrub) _model.Scrub(TimeAt(_pointer.X));
        else if (_drag is DragKind.Move or DragKind.Resize) UpdateDrag();
        else if (_drag == DragKind.None && Hit(_pointer) is { } hit)
        {
            ToolTip.SetTip(this, hit.Clip.Label + (hit.Clip.StartTimeMs.HasValue ? $" · {hit.Clip.StartTimeMs:0} ms" :
                LaneAt(_pointer)?.IsVariationChild == true ? " · source order, preview time unavailable" : "") +
                (hit.Clip.Reason is { } reason ? " · " + reason : ""));
            return;
        }
        if (_drag == DragKind.None)
        {
            var row = LaneAt(_pointer);
            ToolTip.SetTip(this, row?.IsVariationChild == true ? row.RowDescription : null);
            return;
        }
        e.Handled = true;
        InvalidateVisual();
    }

    private void UpdateDrag()
    {
        var delta = (_pointer.X - _dragStartX) / _scale;
        _crossedThreshold |= Math.Abs(_pointer.X - _dragStartX) >= 3;
        bool resize = _drag == DragKind.Resize;
        if (!resize && _crossedThreshold && _move is null && _dragClip is { } anchor)
        {
            _move = _model!.BeginTimelineMove(anchor);
            if (_move.Problem is { } problem) _model.ShowStatus(problem);
        }
        var desired = _originalStart + delta + (resize && !_resizeFromLeft ? _originalDuration : 0);
        if (MagnetEnabled && _dragClip is { } clip)
        {
            IReadOnlyList<AnimationEditorTimelineClip> moving = _move?.MovingClips ?? [clip];
            desired = _model!.SnapTimelineTime(desired, resize ? 0 : _originalDuration, 7 / _scale, moving);
        }
        if (resize) _ghostDuration = Math.Clamp(Math.Round(_resizeFromLeft
            ? _originalStart + _originalDuration - desired : desired - _originalStart), 1, 600000);
        else
        {
            _ghostStart = Math.Clamp(Math.Round(desired), -600000, 600000);
            _move?.Preview((int)Math.Round(_ghostStart - _originalStart));
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == DragKind.None) return;
        _pointer = e.GetPosition(this);
        if (_model is { } model && _dragSource == model.Text)
        {
            if (_drag is DragKind.Move or DragKind.Resize) UpdateDrag();
            if (_drag == DragKind.Box)
            {
                var found = _hits.Where(hit => Marquee().Intersects(hit.Rect)).Select(hit => hit.Clip);
                if (_addBox) found = found.Concat(model.TimelineLanes.SelectMany(lane => lane.Clips).Where(model.IsTimelineClipSelected));
                model.SelectTimelineElements(found);
            }
            else if (_drag == DragKind.Resize && _crossedThreshold && model.CanEdit && _dragClip is { } resized)
                model.ResizeClip(resized, (int)_ghostDuration);
            else if (_drag == DragKind.Move && _dragClip is { } clip)
            {
                if (!_crossedThreshold && _collapseOnClick) model.SelectClip(clip);
                else if (_crossedThreshold && _move is not null) model.ApplyTimelineMove(_move);
            }
        }
        _drag = DragKind.None; _dragSource = null; _dragClip = null; _move = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        InvalidateVisual();
    }

    private Rect Marquee() => new(Math.Min(_pressPoint.X, _pointer.X), Math.Min(_pressPoint.Y, _pointer.Y),
        Math.Max(1, Math.Abs(_pressPoint.X - _pointer.X)), Math.Max(1, Math.Abs(_pressPoint.Y - _pointer.Y)));

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    { base.OnPointerCaptureLost(e); _drag = DragKind.None; _dragSource = null; _move = null; InvalidateVisual(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_model is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Z) { _model.Undo(); e.Handled = true; }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Y) { _model.Redo(); e.Handled = true; }
        else if (!_model.HasTimelineMultiSelection && e.Key == Key.Delete) { _model.RemoveSelectedFrame(); e.Handled = true; }
        else if (!_model.HasTimelineMultiSelection && e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key is Key.Left or Key.Right)
        { _model.MoveSelectedFrame(e.Key == Key.Left ? -1 : 1); e.Handled = true; }
    }

    private (AnimationEditorTimelineClip Clip, Rect Rect)? Hit(Point point)
    {
        for (var index = _hits.Count - 1; index >= 0; index--)
            if (_hits[index].Rect.Contains(point)) return _hits[index];
        return null;
    }

    private static double NiceTick(double interval)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1, interval))));
        return new[] { 1d, 2, 5, 10 }.Select(value => value * magnitude).First(value => value >= interval);
    }

    private static string ShortLabel(string label)
    {
        var index = label.LastIndexOf('/');
        return index < 0 ? label : label[(index + 1)..];
    }

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
    private static void DrawText(DrawingContext context, string value, Point point, double width, double size, IBrush brush)
    {
        if (width < 1) return;
        var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default), size, brush) { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        context.DrawText(text, point);
    }
}
