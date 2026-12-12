using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    internal bool EditCaseSettingsAndCondition(string track, AnimationFrameVariationCase source,
        IReadOnlyList<(AnimationPropertyCase Source, string Value)> settings, AnimationVariationCondition? condition, bool? conditionalAudio = null)
    {
        if (!CanEdit || !CommitSelectedFrame()) return false;
        if (!Document.AllVariationCases.Any(s => ReferenceEquals(s, source)))
        { SetStatus("The animation changed. Reopen this variation."); return false; }
        if (!Document.TryEditCaseSettings(settings, out var withSettings, out var reason))
        { SetStatus(reason ?? "The case settings could not be updated."); return false; }
        var owner = withSettings!.AllVariationCases.SingleOrDefault(s => s.SourcePath == source.SourcePath);
        if (owner is null) { SetStatus("The source case changed. Reopen this variation."); return false; }
        var result = withSettings;
        var selectedOrdinal = SelectedFrame?.Ordinal ?? 0;
        if (conditionalAudio.HasValue)
        {
            if (!withSettings.TrySetCaseSound(track, owner, conditionalAudio.Value, out result, out reason))
            { SetStatus(reason ?? "The conditional sound could not be updated."); return false; }
            owner = result!.AllVariationCases.SingleOrDefault(s => s.SourcePath == source.SourcePath);
            if (owner is null) { SetStatus("The sound edit changed the source case."); return false; }
            if (SelectedFrame is { } selected)
            {
                var path = withSettings.AllVariationCases.FirstOrDefault(c => c.BranchId == withSettings.Frames[selectedOrdinal].BranchId)?.SourcePath;
                var branch = path is null ? "root" : result.AllVariationCases.FirstOrDefault(c => c.SourcePath == path)?.BranchId;
                var prior = withSettings.Frames.Take(selectedOrdinal).Count(f => f.TrackTagName == selected.TrackTagName &&
                    f.BranchId == withSettings.Frames[selectedOrdinal].BranchId);
                selectedOrdinal = result.Frames.Where(f => f.TrackTagName == selected.TrackTagName && f.BranchId == branch).Skip(prior).FirstOrDefault()?.Ordinal ??
                    result.Frames.FirstOrDefault(f => f.BranchId == owner.BranchId)?.Ordinal ?? 0;
            }
        }
        if (condition is not null && !result!.TryChangeVariationCondition(track, owner, condition, selectedOrdinal, out selectedOrdinal, out result, out reason, Preview.ExpandAnimationEditorSource))
        { SetStatus(reason ?? "The condition could not be changed."); return false; }
        return Accept(result!, Math.Clamp(selectedOrdinal, 0, Math.Max(0, result!.Frames.Count - 1)), "Variation settings updated.");
    }
}
