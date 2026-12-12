using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Wcc.Core.References;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    public Func<IReadOnlyList<string>, Task<AnimationEditorImageImportResult>>? ImportSoundsAsync { get; set; }
    public Func<IReadOnlyList<WccSoundFileChoice>>? ReadSoundChoices { get; set; }
    internal Func<bool>? IsSoundScopeCurrent { get; set; }
    public bool CanImportTrackMedia => CanEdit && (ImportImagesAsync is not null || ImportSoundsAsync is not null);
    public IReadOnlyList<UnitAnimationEditorTrack> EmptyTracks => Document.DeclaredTracks.Where(track => track.IsEmpty && track.CanAppendMedia).ToArray();

    private static string SoundLaneLabel(UnitAnimationStrikeResults outcomes, string trackName) =>
        outcomes == UnitAnimationStrikeResults.All ? "Sound · " + trackName :
        $"Sound · {((AnimationTrackCondition)outcomes).Label()} · {trackName}";

    private AnimationEditorTimelineLane TrackLane(string label, string tag, IReadOnlyList<AnimationEditorTimelineClip> clips,
        bool sound, bool halo, UnitAnimationStrikeResults? outcomes)
    {
        var condition = outcomes.HasValue && outcomes != UnitAnimationStrikeResults.All
            ? (AnimationTrackCondition)outcomes.Value : AnimationTrackCondition.Always;
        var track = Document.DescribeTrack(tag, sound ? AnimationTrackMedia.Audio : AnimationTrackMedia.Images, condition,
            clips.FirstOrDefault()?.FrameOrdinal, clips.FirstOrDefault()?.StartTimeMs);
        if (sound && outcomes is null) condition = track.Settings.Condition;
        var previewTag = halo ? tag + " halo" : tag;
        if (track.Settings.Name != tag)
            label = halo ? "Halo · " + track.Settings.Name : sound && condition != AnimationTrackCondition.Always
                ? track.Settings.Name + " · " + condition.Label() : track.Settings.Name;
        return new(label, clips, sound) { Track = track, PreviewTrack = previewTag, Condition = condition,
            IsPreviewEnabled = Preview.TrackIsEnabled(previewTag, sound, condition) };
    }

    public bool ToggleTrackPreview(AnimationEditorTimelineLane lane)
    {
        if (!_disposed && lane.Preset is { } call && TimelineLanes.Contains(lane))
        {
            Preview.SetPresetPreviewEnabled(call, !lane.IsPreviewEnabled);
            _enginePreview?.SetPresetPreviewEnabled(call, !lane.IsPreviewEnabled);
            RebuildTimeline();
            return true;
        }
        if (_disposed || lane.Track is null || lane.IsVariationChild && !lane.CanToggleVariationSound) return false;
        Preview.SetTrackPreviewEnabled(lane.PreviewTrack, lane.IsSound, lane.Condition, !lane.IsPreviewEnabled);
        _enginePreview?.SetTrackPreviewEnabled(lane.PreviewTrack, lane.IsSound, lane.Condition, !lane.IsPreviewEnabled);
        RebuildTimeline();
        return true;
    }

    public bool DeleteTrack(AnimationEditorTimelineLane lane)
    {
        if (!CanEdit || lane.Track?.CanDelete != true || lane.Clips.Any(clip => clip.FrameOrdinal < 0) ||
            !CommitSelectedFrame()) return false;
        if (HasGeneratedTrackSource(lane.Track.Tag)) return false;
        if (!_document.TryDeleteTrack(lane.Track.Tag, lane.Clips.FirstOrDefault()?.FrameOrdinal, out var candidate, out var problem))
        { SetStatus(problem ?? "This track could not be deleted."); return false; }
        return Accept(candidate!, 0, $"Deleted [{lane.Track.Tag}] from the animation draft.");
    }

    public async Task<bool> WriteTrackAsync(AnimationTrackSettings settings, AnimationTrackSeries series,
        IReadOnlyList<string> pickedFiles, string? existingTag = null, int? frameOrdinal = null, string? destinationTag = null,
        IReadOnlyList<string>? soundReferences = null)
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        soundReferences ??= [];
        if (soundReferences.Count + (long)pickedFiles.Count > UnitAnimationEditorDocument.MaximumSequenceFrames)
        { SetStatus($"A track accepts at most {UnitAnimationEditorDocument.MaximumSequenceFrames} media entries at once."); return false; }
        if (soundReferences.Count > 0 && (settings.Media != AnimationTrackMedia.Audio || IsSoundScopeCurrent?.Invoke() == false))
        { SetStatus("The sound destination or its resource scope changed. Reopen the track dialog."); return false; }
        var creating = existingTag is null;
        var moving = destinationTag is not null && destinationTag != existingTag;
        var source = moving || series.ReplaceFrames || settings.HasPresentationChanges ? existingTag : null;
        var destination = creating || moving ? destinationTag ?? UnitAnimationEditorDocument.TagForTrackName(settings.Name) : null;
        if (HasGeneratedTrackSource(source, destination)) return false;
        if (!_document.TryWriteTrack(settings, existingTag, frameOrdinal, soundReferences, series, out var candidate, out var problem,
            preparingImport: pickedFiles.Count != 0, destinationTag: destinationTag, expandConditions: Preview.ExpandAnimationEditorFrames))
        { SetStatus(problem ?? "This track could not be updated."); return false; }
        if (pickedFiles.Count == 0) return Accept(candidate!, _selectedFrame?.Ordinal ?? 0, "Track settings updated.");
        var import = settings.Media == AnimationTrackMedia.Images ? ImportImagesAsync : ImportSoundsAsync;
        if (import is null) { SetStatus("Media import requires a writable unit package."); return false; }
        var revision = _revision;
        _busy = true;
        RaiseState();
        try
        {
            var result = await import(pickedFiles);
            if (_disposed) return false;
            if (revision != _revision || result.Error is not null || result.WmlPaths.Count != pickedFiles.Count)
            { SetStatus(result.Error ?? "The draft or import selection changed before the track was created."); return false; }
            if (!_document.TryWriteTrack(settings, existingTag, frameOrdinal, soundReferences.Concat(result.WmlPaths).ToArray(),
                series, out candidate, out problem, destinationTag: destinationTag, expandConditions: Preview.ExpandAnimationEditorFrames))
            { SetStatus(problem ?? "The imported media could not be placed in this track."); return false; }
            return Accept(candidate!, _selectedFrame?.Ordinal ?? 0, "Track and media added to the animation draft.");
        }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        { if (!_disposed) SetStatus(failure.Message); return false; }
        finally { _busy = false; if (!_disposed) RaiseState(); }
    }

    private bool HasGeneratedTrackSource(params string?[] tags)
    {
        if (!Text.Contains('{') || tags.All(tag => tag is null)) return false;
        var expansion = Preview.ExpandAnimationEditorSource(Text);
        if (expansion.Expansions.Count == 0) return false;
        var expanded = UnitAnimationEditorDocument.Create(expansion.ExpandedText);
        var shared = tags.OfType<string>().FirstOrDefault(tag => expanded.HasAdditionalTrackSource(tag, _document));
        if (shared is null) return false;
        SetStatus($"A macro supplies frames or settings to [{shared}]. Edit the owning call to change that track.");
        return true;
    }
}
