using System;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Wcc.App.ViewModels;
using Wcc.App.Views.Controls;

namespace Wcc.App.Views;

public partial class AnimationEditorWindow : Window
{
    private readonly AnimationEditorWindowViewModel _model;
    private readonly AnimationScenePreviewView _scene;
    private readonly DispatcherTimer _liveFieldTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private long _moveGeneration;
    private object? _moveFrame;
    private object? _moveTimeline;
    private string? _moveClipKey, _moveTarget;
    public AnimationEditorWindow() : this(new("Animation Editor", "[animation]\n[frame]\nduration=100\n[/frame]\n[/animation]",
        new MainWindowViewModel(), _ => { }, null, true)) { }

    public AnimationEditorWindow(AnimationEditorWindowViewModel model)
    {
        InitializeComponent();
        _model = model;
        DataContext = model;
        var timeline = this.FindControl<AnimationTimelineView>("TimelineView")!;
        _scene = this.FindControl<AnimationScenePreviewView>("ScenePreview")!;
        _scene.LayerSelected += (_, args) => args.Cancel = !model.SelectPreviewLayer(args.Layer);
        _scene.MoveStarting += (_, args) =>
        {
            args.Frame = model.PreparePreviewMove(seekToStart: !_scene.ShowsImageOutlines);
            _moveGeneration = model.DraftGeneration;
            _moveTimeline = model.Preview.AnimationEditorPreviewTimeline;
            _moveFrame = model.SelectedFrame;
            _moveClipKey = model.SelectedClip?.Key;
            _moveTarget = model.PreviewMoveTarget;
        };
        _scene.MoveCompleted += (_, args) =>
        {
            if (model.DraftGeneration == _moveGeneration && ReferenceEquals(_moveTimeline, model.Preview.AnimationEditorPreviewTimeline) &&
                ReferenceEquals(_moveFrame, model.SelectedFrame) &&
                _moveClipKey == model.SelectedClip?.Key && _moveTarget == model.PreviewMoveTarget)
                model.MoveSelectedInPreview(args.DeltaX, args.DeltaY);
        };
        _scene.CanMoveSelection = model.CanMoveInPreview;
        model.PropertyChanged += ModelChanged;
        _liveFieldTimer.Tick += CommitLiveFields;
        timeline.AddHandler(DragDrop.DragOverEvent, TimelineDragOver);
        timeline.AddHandler(DragDrop.DropEvent, TimelineDrop);
        Closed += (_, _) => { _liveFieldTimer.Stop(); _liveFieldTimer.Tick -= CommitLiveFields; model.PropertyChanged -= ModelChanged; model.Dispose(); };
        model.RefreshCapabilities();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AnimationEditorWindowViewModel.HasBufferedChanges))
        {
            _liveFieldTimer.Stop();
            if (_model.HasBufferedChanges) _liveFieldTimer.Start();
        }
        if (args.PropertyName == nameof(AnimationEditorWindowViewModel.CanMoveInPreview)) _scene.CanMoveSelection = _model.CanMoveInPreview;
        if (args.PropertyName == nameof(AnimationEditorWindowViewModel.SelectedClip)) _scene.ClearLayerHighlight();
    }

    private async void GeneralSettingsClicked(object? sender, RoutedEventArgs e) =>
        await AnimationSettingsWindow.EditAsync(this, _model);
    private async void WesnothPreviewClicked(object? sender, RoutedEventArgs e)
    {
        if (_model.OpenWesnothImagePreview() is not { } preview) return;
        try { await new WesnothAnimationPreviewWindow { DataContext = preview }.ShowDialog(this); }
        finally { _model.CloseWesnothImagePreview(); }
    }
    private void CommitLiveFields(object? sender, EventArgs args)
    {
        _liveFieldTimer.Stop();
        if (_model.HasBufferedChanges) _model.CommitSelectedFrame();
    }

    private async void InspectWmlClicked(object? sender, RoutedEventArgs e)
    {
        var source = _model.Document;
        var range = source.GetFrameSourceRange(_model.SelectedSourceFrame?.Ordinal ?? -1);
        if (range is null && _model.SelectedClip?.Sound is { ArgumentOffset: { } offset, Argument: { } argument })
            range = (offset, argument.Length);
        var window = new RawCodeEditorWindow(_model.Title + " · WML", source.Text, isReadOnly: true,
            descriptionText: _model.SourceSummary + "  " + _model.Notice, initialSelectionStart: range?.Start,
            initialSelectionLength: range?.Length ?? 0);
        window.Opened += (_, _) =>
        {
            if (window.FindControl<WmlEditorWorkspaceView>("CodeView") is { } view) view.SourceDocumentFactory = (_, _) => null;
        };
        await window.ShowDialog(this);
    }
    private void UndoClicked(object? sender, RoutedEventArgs e) => _model.Undo();
    private void RedoClicked(object? sender, RoutedEventArgs e) => _model.Redo();
    private void DuplicateClicked(object? sender, RoutedEventArgs e) => _model.DuplicateSelectedFrame();
    private void RemoveClicked(object? sender, RoutedEventArgs e) => _model.RemoveSelectedFrame();
    private void CancelClicked(object? sender, RoutedEventArgs e) => Close();
    private void ApplyClicked(object? sender, RoutedEventArgs e) { if (_model.TryApply()) Close(); }

    private async void ImageEditorClicked(object? sender, RoutedEventArgs e)
    {
        if (_model.EditSelectedImageAsync is not { } edit || !_model.CommitSelectedFrame() || !_model.CanEditSelectedFrame) return;
        try { await edit(_model); }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        { _model.ShowStatus(failure.Message); }
    }

    private void TimelineDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = _model.CanImportTrackMedia && e.DataTransfer.TryGetFiles()?.Any(item => item is IStorageFile) == true
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void TimelineDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_model.CanImportTrackMedia || e.DataTransfer.TryGetFiles() is not { } items) return;
        var paths = items.OfType<IStorageFile>().Select(item => item.TryGetLocalPath())
            .Where(path => path is not null).Cast<string>().ToArray();
        var lane = sender is AnimationTimelineView timeline ? timeline.LaneAt(e.GetPosition(timeline)) : null;
        var destination = lane?.Track;
        await OpenTrackMediaDialog(paths, destination?.CanAppendMedia == true ? destination.Tag : null,
            lane?.IsVariationChild == true ? lane : null);
    }
}
