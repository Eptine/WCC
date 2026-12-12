using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    public async Task<bool> ImportCaseMediaAsync(UnitAnimationEditorDocument expected, AnimationEditorTimelineLane lane,
        IReadOnlyList<string> files, IReadOnlyList<string> references, AnimationTrackSeries series)
    {
        if (!CanEdit || !CommitSelectedFrame() || _document != expected || lane.Track is not { } track ||
            expected.AllVariationCases.FirstOrDefault(item => item.BranchId == lane.VariationBranchId) is not { } source)
        { SetStatus("The selected variation changed. Reopen the import dialog."); return false; }
        var import = lane.IsSound ? ImportSoundsAsync : ImportImagesAsync;
        if (files.Count > 0 && import is null || references.Count > 0 && (!lane.IsSound || IsSoundScopeCurrent?.Invoke() == false)) return false;
        var media = lane.IsSound ? AnimationTrackMedia.Audio : AnimationTrackMedia.Images;
        var cue = lane.Clips.Any(clip => clip.Key == SelectedClip?.Key) ? SelectedClip?.FrameOrdinal : null;
        var placeholders = files.Select(_ => lane.IsSound ? "cue.ogg" : "pose.png");
        if (!expected.TryWriteCaseMedia(source, track.Tag, media, references.Concat(placeholders).ToArray(), series, cue, out var draft, out var first, out var why))
        { SetStatus(why ?? "The variation cannot accept this media."); return false; }
        if (files.Count == 0) return Accept(draft!, first, "Variation cue updated.");
        _busy = true;
        RaiseState();
        try
        {
            var result = await import!(files);
            if (_disposed) return false;
            if (_document != expected || result.Error is not null || result.WmlPaths.Count != files.Count)
            { SetStatus(result.Error ?? "The draft or import changed before the media was placed."); return false; }
            if (!expected.TryWriteCaseMedia(source, track.Tag, media, references.Concat(result.WmlPaths).ToArray(), series, cue, out draft, out first, out why))
            { SetStatus(why ?? "The variation could not be updated."); return false; }
            return Accept(draft!, first, "Media added to the selected variation.");
        }
        catch (Exception failure) when (failure is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        { if (!_disposed) SetStatus(failure.Message); return false; }
        finally { _busy = false; if (!_disposed) RaiseState(); }
    }

    public bool CanReplaceVariationImages => CanImportImages && _selectedFrame is { CanEdit: true, BranchId: not "root", Image.Length: > 0 } &&
        (_selectedClip is null or { Component: "image", IsPlaceholder: false });

    public async Task<bool> ReplaceVariationImagesAsync(IReadOnlyList<string> paths)
    {
        if (!CanReplaceVariationImages || paths.Count == 0 || !CommitSelectedFrame() || _selectedFrame is not { } target) return false;
        if (paths.Count > UnitAnimationEditorDocument.MaximumSequenceFrames)
        { SetStatus("This image selection exceeds the supported number of poses."); return false; }
        var source = _document;
        // Check the physical case and pose count before importing package assets.
        if (!source.TryReplaceCaseImages(target.Ordinal, Enumerable.Repeat("pose.png", paths.Count).ToArray(),
            out _, out _, out var reason))
        { SetStatus(reason!); return false; }
        _busy = true;
        RaiseState();
        try
        {
            var imported = await ImportImagesAsync!(paths);
            if (_disposed) return false;
            if (_document != source || imported.Error != null || imported.WmlPaths.Count != paths.Count)
            { SetStatus(imported.Error ?? "The draft or image selection changed during import."); return false; }
            if (!source.TryReplaceCaseImages(target.Ordinal, imported.WmlPaths, out var updated, out var first, out reason))
            { SetStatus(reason!); return false; }
            return Accept(updated!, first, $"Replaced this case’s images with {paths.Count} poses.");
        }
        catch (Exception failure) when (failure is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        { if (!_disposed) SetStatus(failure.Message); return false; }
        finally { _busy = false; if (!_disposed) RaiseState(); }
    }
}
