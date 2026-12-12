using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.Core.Units;

namespace Wcc.App.ViewModels;

public sealed partial class AnimationEditorWindowViewModel
{
    private bool _showAnimationConditions;
    private UnitAnimationEditorDocument? _conditionRowDocument;
    private AnimationFrameVariationCase[] _unassignedCases = [];

    private void AppendAnimationConditionRows(List<AnimationEditorTimelineLane> lanes, UnitAnimationPreviewContext context)
    {
        if (Document.AllVariationCases.Count == 0) return;
        if (_conditionRowDocument != Document)
        {
            _conditionRowDocument = Document;
            var represented = Document.FrameVariationCases.Select(item => item.BranchId).ToHashSet(StringComparer.Ordinal);
            foreach (var tag in Document.TrackTagNames)
                represented.UnionWith(ReadPropertyCases(tag).Select(item => item.Source.BranchId));
            _unassignedCases = Document.AllVariationCases.Where(item => !represented.Contains(item.BranchId) &&
                item.SourceDetails.Length > 0).ToArray();
        }
        if (_unassignedCases.Length == 0) return;
        var activity = VariationActivity(context);
        var parent = new AnimationEditorTimelineLane("Other animation source", [])
        {
            HasVariations = true, IsVariationExpanded = _showAnimationConditions, IsAnimationConditionGroup = true,
            ActiveVariationSummary = string.Join(" · ", _unassignedCases.Where(item => activity.Branch(item.BranchId) == true)
                .Select(item => AnimationEditorTimelineLane.ConditionName(item.Label)).Concat(_unassignedCases.Any(item => activity.Branch(item.BranchId) is null)
                    ? ["Preview match unknown"] : []))
        };
        lanes.Add(parent);
        if (!_showAnimationConditions) return;
        foreach (var source in _unassignedCases)
        {
            var active = activity.Branch(source.BranchId);
            lanes.Add(new(source.Label, [])
            {
                IsAnimationConditionGroup = true, VariationBranchId = source.BranchId, VariationLabel = source.Label, SourceLine = source.SourceLine,
                IsVariationActive = active == true, IsVariationActivityKnown = active.HasValue,
                SourceDetails = source.SourceDetails.Length > 0 ? source.SourceDetails : "Animation matching settings"
            });
        }
    }
}
