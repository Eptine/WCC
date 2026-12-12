using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Wcc.App.ViewModels;
using Wcc.Core.References;
using Wcc.Core.Units;

namespace Wcc.App.Views;

public partial class AnimationEditorWindow
{
    private static readonly string[] TrackImagePatterns = ["*.png", "*.webp", "*.jpg", "*.jpeg"];

    internal async void AddEmptyTrackClicked(object? sender, RoutedEventArgs e)
    {
        if (_model.CanEdit && _model.CommitSelectedFrame())
            await new AnimationTrackDialog(_model, [], AnimationTrackMedia.Images).ShowDialog(this);
    }

    internal async void ImportTrackMediaClicked(object? sender, RoutedEventArgs e)
    {
        if (!_model.CanImportTrackMedia || !_model.CommitSelectedFrame()) return;
        var draft = _model.Document;
        var selectedCase = _model.TimelineLanes.FirstOrDefault(row => row.IsVariationChild &&
            row.Clips.Any(clip => clip.Key == _model.SelectedClip?.Key));
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Choose animation images or sounds", AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Animation media") { Patterns = TrackImagePatterns.Concat(WccPackageMusicImporter.FilePatterns).ToArray() },
                new FilePickerFileType("Images") { Patterns = TrackImagePatterns },
                new FilePickerFileType("Sounds") { Patterns = WccPackageMusicImporter.FilePatterns }]
        });
        if (draft != _model.Document) { _model.ShowStatus("The animation changed. Choose the import destination again."); return; }
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (selectedCase is not null && (selectedCase.IsSound != paths.All(path =>
            WccPackageMusicImporter.FilePatterns.Contains("*" + Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) ||
            selectedCase.PreviewTrack.EndsWith(" halo", StringComparison.Ordinal))) selectedCase = null;
        await OpenTrackMediaDialog(paths, preferredCase: selectedCase);
    }

    internal async Task OpenTrackMediaDialog(IReadOnlyList<string> paths, string? emptyTag = null, AnimationEditorTimelineLane? preferredCase = null)
    {
        if (!_model.CanImportTrackMedia || paths.Count == 0 || !_model.CommitSelectedFrame()) return;
        var images = paths.All(path => TrackImagePatterns.Contains("*" + Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));
        var sounds = paths.All(path => WccPackageMusicImporter.FilePatterns.Contains("*" + Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));
        if (paths.Count > UnitAnimationEditorDocument.MaximumSequenceFrames || !(images || sounds))
        { _model.ShowStatus($"Choose a series of up to {UnitAnimationEditorDocument.MaximumSequenceFrames} images or sounds for one track."); return; }
        if (preferredCase is not null && (preferredCase.Track is null || preferredCase.IsSound != sounds ||
            preferredCase.PreviewTrack.EndsWith(" halo", StringComparison.Ordinal) || !_model.TimelineLanes.Contains(preferredCase)))
        { _model.ShowStatus("Choose a current image variation for pictures or a sound variation for audio."); return; }
        await new AnimationTrackDialog(_model, paths, images ? AnimationTrackMedia.Images : AnimationTrackMedia.Audio,
            preferredEmptyTrack: emptyTag, preferredCase: preferredCase).ShowDialog(this);
    }

    private static AnimationEditorTimelineLane? LaneOf(object? sender) => sender is Control control
        ? (control.Tag ?? control.DataContext) as AnimationEditorTimelineLane : null;

    internal async void EditTrackSettingsClicked(object? sender, RoutedEventArgs e)
    {
        var lane = LaneOf(sender);
        if (lane is null || !_model.CommitSelectedFrame()) return;
        if (lane.Preset is { } call)
            await new AnimationTrackPresetDialog(_model, call).ShowDialog<bool>(this);
        else if (lane.Track is { } track)
            await new AnimationTrackDialog(_model, [], track.Settings.Media, lane).ShowDialog(this);
    }

    internal void ToggleTrackPreviewClicked(object? sender, RoutedEventArgs e)
    {
        if (LaneOf(sender) is { } lane) _model.ToggleTrackPreview(lane);
    }
}
