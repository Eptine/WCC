using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static string? LoadedLeaderReviewFallback(WccProjectComposedFile file, WccScenarioFieldEditSessionState state,
        IReadOnlyDictionary<string, LoadedScenarioView> views, IReadOnlyDictionary<string, LoadedSourceUses> uses, CancellationToken token)
    {
        var batch = file.Candidate;
        var regions = file.Regions.Where(region => region.LeaderAddition is not null).ToArray();
        if (regions.Length != file.Request.LeaderAdditions.Count) return "A new leader has no exact composed insertion.";
        var plan = state.Plan!;
        var selected = views[state.Context.SemanticKey];
        foreach (var region in regions)
        {
            token.ThrowIfCancellationRequested();
            var edit = region.LeaderAddition!;
            var original = edit.Snapshot;
            var parent = original.SideOwner;
            if (selected.Scenario.DirectChildren.Where(original.SameOwner).Take(2).ToArray() is not [var selectedSide] ||
                LiteralClosingLine(parent, batch.Source) is not { } anchor || parent.OpeningOrigin is not { } opening ||
                parent.ClosingOrigin is not { } closing || parent.OpeningExpansionStack.Count != 0 ||
                region.Before.Length != 0 || region.Before.StartOffset != anchor.StartOffset || original.InsertionOffset != anchor.StartOffset ||
                region.After.Text != WccScenarioLeaderAdditionPlanner.PlanPatch(edit).ReplacementText ||
                !region.After.Text.EndsWith('\n') && !region.After.Text.EndsWith('\r') ||
                region.After.StartOffset == 0 || batch.CandidateSource.Text[region.After.StartOffset - 1] is not ('\r' or '\n') ||
                batch.MapRange(opening) is not { } newOpening || newOpening.Text != opening.Text ||
                batch.MapRange(anchor) is not { } newAnchor || newAnchor.Text != anchor.Text ||
                region.After.StartOffset < newOpening.StartOffset + newOpening.Length ||
                region.After.StartOffset + region.After.Length > newAnchor.StartOffset)
                return "The new leaders do not occupy a whole insertion at the directly authored side's closing line.";
            ValidateLeaderAdditionBinding(edit, state, selected.Scenario, selectedSide, selected.Projection);
            var fragment = new WmlStaticSource("wcc-new-leader-fragment", region.After.Text, isAuthored: false);
            var guarded = edit.Leaders.Any(leader => leader.DifficultyValues.Count != 0);
            if (WccScenarioEventSourcePlanner.HasUnsafeControls(fragment.Text))
                return "The new leader carries preprocessor state outside its own fields.";
            foreach (var (contextKey, view) in views)
            {
                token.ThrowIfCancellationRequested();
                if (view.Scenario.DirectChildren.Where(original.SameOwner).Take(2).ToArray() is not [var side] ||
                    side is not { IsAmended: false, HasUnresolvedContributions: false, OpeningOutputOffset: { } start,
                        ClosingOutputOffset: { } end, OpeningExpansionStack.Count: 0, ClosingExpansionStack.Count: 0 })
                    return "The leader has no matching directly authored side in a declared difficulty.";
                if (!ReferenceEquals(view, selected) && !WccScenarioLeaderAdditionPlanner.SameLayout(original,
                    WccScenarioLeaderAdditionPlanner.Read(batch.Source, side, plan, view.Projection)))
                    return "The existing leader topology differs between the declared difficulties.";
                var evaluation = view.Projection.SourceEvaluation!;
                var output = end - (closing.StartOffset - anchor.StartOffset);
                if (output <= start || evaluation.Text[output - 1] is not ('\r' or '\n') ||
                    !uses[contextKey].HasOnlyDirectOutput(anchor, output))
                    return "The leader insertion line also contributes to another output or owner in a difficulty.";
                if (guarded && !evaluation.InitialSymbolsUntouched)
                    return "A difficulty symbol can change before the new leader's conditional fields.";
                // Unguarded fields have identical syntax in every view. For conditional
                // fields, read only the inserted rows with this view's proven symbols.
                if (!edit.Leaders.Any(leader => leader.Preset is not null) && (guarded || ReferenceEquals(view, selected)) &&
                    !ReadBackAddedLeaders(edit, fragment, guarded, evaluation.SourceContext!, token))
                    return "The composed leader fields do not resolve to the requested literals in a declared difficulty.";
            }
        }
        return null;
    }

    private static bool ReadBackAddedLeaders(WccScenarioLeaderAdditionEdit edit, WmlStaticSource fragment, bool guarded,
        WmlEvaluationContext context, CancellationToken token)
    {
        var evaluation = guarded
            ? new WmlStaticEvaluator().Evaluate(new(fragment, context, IsInitialEnvironmentComplete: true), token)
            : new WmlStaticEvaluationResult(fragment.Text, [new(0, fragment.Text, new(fragment, 0, fragment.Text.Length), [])],
                [], [fragment], [], true);
        if (!evaluation.IsComplete || evaluation.Invocations.Count != 0 || evaluation.Includes.Count != 0) return false;
        var projection = WmlStaticScalarProjection.Create(evaluation, token);
        if (projection.Diagnostics.Count != 0 || projection.Owners.Count != edit.Leaders.Count) return false;
        for (var index = 0; index < edit.Leaders.Count; index++)
        {
            var payload = edit.Leaders[index];
            var owner = projection.Owners[index];
            if (owner is not { Parent: null, TagName: "leader", IsAmended: false, HasUnresolvedContributions: false,
                OpeningOrigin.Text: "[leader]", ClosingOrigin.Text: "[/leader]", DirectChildren.Count: 0 } ||
                owner.Fields.Count != payload.FieldCount) return false;
            foreach (var (key, requested) in payload.ValuesIn(context))
            {
                if (!WccScenarioFieldValueCodec.TryGetDefinition("leader", key, out var field) ||
                    owner.Fields.GetValueOrDefault(key) is not { IsKnown: true, Contributions: [var written] } value ||
                    written is not { AssignmentOrigin: not null, ValueOrigins: [var origin], ValueMappingIsExact: true } ||
                    !WccScenarioFieldValueCodec.Equivalent(field, value.ValueText, requested) ||
                    origin.Text != WccScenarioFieldValueCodec.EncodeLiteral(field, requested)) return false;
            }
        }
        return true;
    }
}
