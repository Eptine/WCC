using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static CampaignInitialFieldProjection? CurrentScenarioEditMenu(WccProjectSourceEditRequest request,
        WccScenarioFieldEditSessionState state, WccStaticSourceCaptureResult capture, string closure, CancellationToken token)
    {
        if (request.LoadedCampaignMenu is not { IsComplete: true, Entries: [var entry],
                Menu.Projection.SourceEvaluation: { IsComplete: true, MaskedOriginalEvaluation: null } evaluation } catalog ||
            state.Plan is not { } plan || entry.Plan?.CampaignId != plan.CampaignId || entry.OwnerSource is null ||
            state.EntryReview is { } selection && entry.Identity != selection.SelectedEntryIdentity ||
            catalog.Menu.Context.TargetCompatibility != state.Context.TargetCompatibility ||
            catalog.Capture.CaptureRootRevision != state.RootRevisionId ||
            !WccProjectSourceEditCoordinator.SameOptionalDirectory(catalog.Capture.CaptureAddonsPath, state.ConfiguredAddonsPath) ||
            catalog.Capture.CaptureSnapshot is not { } menuCapture || !menuCapture.TryGetTarget(out var menuSnapshot) ||
            capture.CaptureSnapshot is not { } gameCapture || !gameCapture.TryGetTarget(out var gameSnapshot) || !ReferenceEquals(menuSnapshot, gameSnapshot) ||
            LoadedScalarClosures.GetValue(catalog.Capture, ClosureIdentity) != closure ||
            VerifyCampaignContextPlan(entry.Owner, plan, entry.OwnerSource, bindSource: state.EntryReview is null) is not null)
            return null;
        if (evaluation.Sources.Any(input => SameRegionSource(input, request.Source)))
        {
            // A shared file can contain an inactive scenario. A literal scalar still
            // needs no call or output consumer in the menu. Other recipes have wider ranges.
            var settings = request.InitialSettings;
            if (settings is not null && (settings.Music is not null || settings.Schedule is not null ||
                    !settings.Events.All(IsStructuredDialogueReplacement)) || request.StoryEdit is not null || request.DifficultyFields.Count != 0 ||
                request.UnitInstances.Count != 0 && !HasUnitPresetApplication(request)) return null;
            var uses = new LoadedSourceUses(evaluation, request.Source);
            foreach (var placement in request.UnitInstances)
            {
                token.ThrowIfCancellationRequested();
                if (LiteralClosingLine(placement.Snapshot.SideOwner, request.Source) is not { } anchor ||
                    !uses.HasOnlyDirectOutput(anchor, null) ||
                    placement.Entry is { } old && !uses.HasOnlyDirectOutput(old.Range, null)) return null;
            }
            if (request.SideTopology is { } topology)
            {
                if (topology.AddedCount > 0 && (SideAppendAnchor(topology.Snapshot) is not { } anchor ||
                    !uses.HasOnlyDirectOutput(anchor, null))) return null;
                foreach (var removed in topology.Removals)
                {
                    token.ThrowIfCancellationRequested();
                    if (removed.TargetRange is not { } target || !uses.HasOnlyDirectOutput(target, null) ||
                        removed.AmendmentRanges.Any(range => !uses.HasOnlyDirectOutput(range, null))) return null;
                }
            }
            foreach (var edit in request.LeaderAdditions)
            {
                token.ThrowIfCancellationRequested();
                if (LiteralClosingLine(edit.Snapshot.SideOwner, request.Source) is not { } closing ||
                    !uses.HasOnlyDirectOutput(closing, null)) return null;
            }
            foreach (var flag in settings?.SideFlags ?? [])
            {
                token.ThrowIfCancellationRequested();
                var evidence = WccSideFlagPresetSourcePlanner.FindWinningInvocation(flag.SideOwner, request.Source) ??
                    LiteralClosingLine(flag.SideOwner, request.Source);
                if (evidence is null || !uses.HasOnlyDirectOutput(evidence, null)) return null;
            }
            foreach (var edit in settings?.Events ?? [])
            {
                token.ThrowIfCancellationRequested();
                if (!SameRegionSource(edit.Target!.Source, request.Source) || !uses.HasOnlyDirectOutput(edit.Target, null)) return null;
            }
            foreach (var proposal in request.Fields)
            {
                token.ThrowIfCancellationRequested();
                var route = proposal.Route;
                var evidence = proposal.Operation == WmlFieldOperation.Insert ? BooleanInsertionAnchor(route) :
                    route.Kind == WccScenarioFieldRouteKind.DirectToken ? route.Assignment : null;
                if (evidence is null || !uses.HasOnlyDirectOutput(evidence, null)) return null;
            }
        }
        return catalog.Menu;
    }

    private static string? LoadedScenarioScalarReviewFallback(WccProjectComposedFile file,
        IReadOnlyDictionary<string, LoadedScenarioView> views, WmlCampaignEvaluationPlan plan, CancellationToken token,
        IReadOnlyDictionary<string, LoadedSourceUses>? sourceUses = null, bool allowNumericHelpers = false)
    {
        var candidate = file.Candidate;
        var presetPlacements = HasUnitPresetApplication(file.Request);
        var edits = candidate.Edits.Where(edit => edit.Route.RequiresDeclaredScenarioViews).ToArray();
        if (candidate.Edits.Any(edit => edit.Route.Kind != WccScenarioFieldRouteKind.DirectToken &&
                !(edit.Operation == WmlFieldOperation.Insert && edit.Route.RequiresDeclaredScenarioViews) &&
                !(allowNumericHelpers && edit.Route.Kind == WccScenarioFieldRouteKind.ScalarArgument)) ||
            file.Regions.Any(region => RegionMayChangePreprocessorInputs(region, token, presetPlacements)))
            return "Another edit can change the preprocessor inputs selecting these scalar assignments.";
        foreach (var edit in edits)
        {
            var route = edit.Route;
            if (edit.Operation == WmlFieldOperation.Remove)
            {
                if (route.Owner is not { OpeningOrigin: { } opening, ClosingOrigin: { } closing } ||
                    !SameRegionSource(opening.Source, candidate.Source) || !SameRegionSource(closing.Source, candidate.Source) ||
                    !HasComposedAssignmentRemoval(candidate, edit, opening, closing, token))
                    return "A Boolean removal does not preserve the surrounding WML.";
                continue;
            }
            if (edit.ProposedValueOrigin is not { } value || value.Text != edit.RequestedSourceValue ||
                !WccScenarioFieldValueCodec.TryGetDefinition(route.Owner.TagName, route.Key, out var field) ||
                field.Kind != ScenarioInitialFieldKind.Boolean || !WccScenarioFieldValueCodec.Equivalent(field, value.Text, edit.RequestedValue))
                return "The composed Boolean value differs from the requested literal.";
            int start;
            if (edit.Operation == WmlFieldOperation.Insert)
            {
                if (route.Owner is not { OpeningOrigin: { } opening, ClosingOrigin: { } closing } ||
                    BooleanInsertionAnchor(route) is not { } anchor || edit.ReplacementStart != anchor.StartOffset ||
                    edit.ReplacementLength != 0 || !edit.ReplacementText.EndsWith('\n') ||
                    !WmlMultipleAssignmentSyntax.TryRead(edit.ReplacementText, out var inserted, out _, token) ||
                    inserted.Components is not [var component] || component.Key != route.Key ||
                    candidate.MapRange(closing) is not { } mappedClosing || mappedClosing.Text != closing.Text ||
                    candidate.MapRange(opening) is not { } mappedOpening || mappedOpening.Text != opening.Text)
                    return "An inserted Boolean does not match its local closing line.";
                // Value coordinates include all other insertions sharing this line and all preceding patches.
                start = value.StartOffset - component.ValueOffset;
                if (start < mappedOpening.StartOffset + mappedOpening.Length ||
                    start + edit.ReplacementText.Length > mappedClosing.StartOffset ||
                    candidate.CandidateSource.Text[start - 1] != '\n' ||
                    !candidate.CandidateSource.Text.AsSpan(start, edit.ReplacementText.Length).SequenceEqual(edit.ReplacementText))
                    return "An inserted Boolean is outside its composed standalone assignment.";
            }
            else
            {
                if (route is not { Assignment: { } assignment, Target: { } target } ||
                    edit.ReplacementStart != target.StartOffset || edit.ReplacementLength != target.Length ||
                    edit.ReplacementText != value.Text || !WmlMultipleAssignmentSyntax.TryRead(assignment.Text, out var original, out _, token) ||
                    original.Components is not [var before] || before.Key != route.Key ||
                    assignment.StartOffset + before.ValueOffset != target.StartOffset || before.ValueLength != target.Length ||
                    candidate.MapRange(assignment) is not { } mapped)
                    return "A Boolean edit does not map to the requested literal in its authored assignment.";
                start = mapped.StartOffset;
            }
            if (!WmlMultipleAssignmentSyntax.TryReadAt(candidate.CandidateSource.Text, start, out var composed, out _, token) ||
                composed.Components is not [var after] || after.Key != route.Key ||
                start + after.ValueOffset != value.StartOffset || after.ValueLength != value.Length)
                return "A Boolean edit does not map to the requested literal in the composed assignment.";
        }

        if (candidate.Edits.Count == 0) return null;
        var hasHelpers = candidate.Edits.Any(edit => edit.Route.Kind == WccScenarioFieldRouteKind.ScalarArgument);
        for (var index = 0; index < plan.Contexts.Count; index++)
        {
            var declared = plan.Contexts[index];
            var context = declared.SemanticKey;
            var view = views[context];
            var evaluation = view.Projection.SourceEvaluation!;
            var uses = sourceUses?[context] ?? new LoadedSourceUses(evaluation, candidate.Source);
            var footprint = hasHelpers ? new WccScenarioSourceFootprint(evaluation, candidate.Source) : null;
            // A direct companion such as gold can belong to side 1 on EASY but side 2
            // after conditional tag boundaries on HARD. Verify every changed scalar
            // against its own owner and consumers before accepting this mixed batch.
            foreach (var edit in candidate.Edits)
            {
                token.ThrowIfCancellationRequested();
                var route = edit.Route;
                var owner = view.Scenario;
                if (route.Owner.TagName == "side")
                {
                    var matches = owner.DirectChildren.Where(child => child.TagName == "side" &&
                        SameRange(child.OpeningOrigin, route.Owner.OpeningOrigin) &&
                        SameRegistryFrames(child.OpeningExpansionStack, route.Owner.OpeningExpansionStack)).Take(2).ToArray();
                    if (matches is not [var side]) return "A scalar assignment has no unique parent side in every difficulty.";
                    owner = side;
                }
                if (WccScenarioFieldContentScope.CheckOwner(owner) is not null || owner.OpeningOutputOffset is null)
                    return "The scalar field '" + route.Key + "' has no unique known owner in every difficulty.";
                var resolution = owner.ResolveField(route.Key);
                if (route.Kind == WccScenarioFieldRouteKind.ScalarArgument)
                {
                    if (route.LoadedScalar?.MacroContract is not { } helper ||
                        !WccScenarioDifficultyFieldPlanner.MatchesMacroContribution(helper, owner, route.Key, declared, out _) ||
                        !MatchesLoadedDifficultyMacroCalls(helper, index, footprint!, token))
                        return "A numeric argument has a different active definition, winner or consumer in " + declared.DisplayName + ".";
                    var slot = helper.Slots[index];
                    var changedSlot = candidate.Edits.FirstOrDefault(sibling => SameRange(sibling.Route.Target, slot.Argument));
                    file.RecordScenarioField(edit, declared, resolution.ValueText, changedSlot?.RequestedSourceValue ?? slot.Literal);
                    continue;
                }
                if (edit.Operation == WmlFieldOperation.Insert)
                {
                    if (resolution.State != WmlStaticScalarResolutionState.ProvenAbsent || owner.IsAmended ||
                        owner.ClosingOutputOffset is not { } end || owner.ClosingExpansionStack.Count != 0 ||
                        !SameRange(owner.ClosingOrigin, route.Owner.ClosingOrigin) || BooleanInsertionAnchor(route) is not { } anchor)
                        return "The missing Boolean does not have the same appendable owner and proven absence in every difficulty.";
                    var output = end - (owner.ClosingOrigin!.StartOffset - anchor.StartOffset);
                    if (output < 0 || output > 0 && evaluation.Text[output - 1] != '\n' || !uses.HasOnlyDirectOutput(anchor, output))
                        return "The closing line for the missing Boolean has an ambiguous consumer in a difficulty.";
                    file.RecordScenarioField(edit, declared, null, edit.RequestedSourceValue);
                    continue;
                }
                if (resolution.State == WmlStaticScalarResolutionState.ProvenAbsent && context != route.ContextSemanticKey &&
                    uses.HasOnlyDirectOutput(route.Assignment!, null))
                {
                    file.RecordScenarioField(edit, declared, null, null);
                    continue;
                }
                if (resolution.State != WmlStaticScalarResolutionState.Known ||
                    owner.Fields.GetValueOrDefault(route.Key) is not { WinningContribution: { } winner } field)
                    return "The scalar field '" + route.Key + "' has no unique known owner and value in every difficulty.";
                var occurrences = field.Contributions.Where(item => SameRange(item.AssignmentOrigin, route.Assignment)).Take(2).ToArray();
                var occurrence = occurrences.FirstOrDefault();
                // A helper can include the entire physical scenario. Its frames enclose the owner
                // and the literal equally. An argument emitted by a local call has different origins.
                var enclosing = edit.Operation == WmlFieldOperation.Set && !route.RequiresDeclaredScenarioViews &&
                    owner.OpeningExpansionStack is { Count: > 0 } frames && SameRegistryFrames(frames, view.Scenario.OpeningExpansionStack) &&
                    frames.All(frame => !SameRegionSource(frame.Definition.Source, candidate.Source) && frame.InvocationOrigins.Count != 0 &&
                        frame.InvocationOrigins.All(origin => !SameRegionSource(origin.Source, candidate.Source))) ? frames : null;
                if (occurrences.Length > 1 || context == route.ContextSemanticKey && !ReferenceEquals(occurrence, winner) ||
                    occurrence is not null && (occurrence is not { ValueMappingIsExact: true, ValueOrigins: [var origin] } ||
                        !SameDirectOutputFrames(occurrence.ExpansionStack, enclosing) ||
                        !SameDirectOutputFrames(occurrence.ValueExpansionStack, enclosing) || !SameRange(origin, route.Target) ||
                        occurrence.AssignmentOutputLength != route.Assignment!.Length || occurrence.ValueOutputLength != origin.Length) ||
                    !uses.HasOnlyDirectOutput(route.Assignment!, occurrence?.AssignmentOutputOffset, enclosingFrames: enclosing))
                    return "The source assignment for '" + route.Key + "' has a different or additional use in a difficulty.";

                // An earlier edited assignment can be overridden in this view, or an
                // inactive branch can have a different winner. Preserve that literal
                // unless another verified edit in the same batch explicitly changes it.
                if (edit.Operation == WmlFieldOperation.Remove && occurrence is not null)
                {
                    if (WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(evaluation.Text, occurrence.AssignmentOutputOffset,
                            occurrence.AssignmentOutputOffset + occurrence.AssignmentOutputLength, token, HasMultipleDeletions(candidate)))
                        return "Removing this Boolean may join a continued WML operand in a difficulty.";
                    if (ReferenceEquals(occurrence, winner) && owner.HasUnresolvedContributions)
                        return "An unresolved contribution could become effective after removing this Boolean.";
                }
                if (ReferenceEquals(occurrence, winner) && edit.Operation == WmlFieldOperation.Set)
                {
                    file.RecordScenarioField(edit, declared, resolution.ValueText, edit.RequestedSourceValue);
                    continue;
                }
                // Two difficulties may each edit a different direct contributor to the same
                // key. Consult the history after every requested removal, in evaluation order.
                var survivor = field.Contributions.LastOrDefault(item => !edits.Any(sibling => sibling.Operation == WmlFieldOperation.Remove &&
                    SameRange(sibling.Route.Assignment, item.AssignmentOrigin)));
                if (survivor is null && !owner.HasUnresolvedContributions)
                {
                    file.RecordScenarioField(edit, declared, resolution.ValueText, null);
                    continue;
                }
                var alternate = "The other effective value of '" + route.Key + "' in " + declared.DisplayName;
                if (survivor is not { AssignmentOrigin: { } other, ValueOrigins: [var otherValue], ValueMappingIsExact: true })
                    return alternate + " has no exact assignment and literal origin.";
                if (!SameDirectOutputFrames(survivor.ExpansionStack, enclosing) || !SameDirectOutputFrames(survivor.ValueExpansionStack, enclosing))
                    return alternate + " is emitted by a different macro expansion.";
                if (!SameRegionSource(other.Source, candidate.Source) || !SameRegionSource(otherValue.Source, other.Source))
                    return alternate + " comes from another source.";
                if (!evaluation.Text.AsSpan(survivor.ValueOutputOffset, survivor.ValueOutputLength).SequenceEqual(otherValue.Text))
                    return alternate + " differs from its source literal.";
                if (!WccScenarioFieldValueCodec.TryGetDefinition(owner.TagName, route.Key, out var definition) ||
                    !WccScenarioFieldValueCodec.IsSupportedResolvedValue(definition, otherValue.Text))
                    return alternate + " is outside the field's supported literal values.";
                if (candidate.MapRange(other)?.Text != other.Text && !candidate.Edits.Any(sibling => sibling.Operation == WmlFieldOperation.Set &&
                        SameRange(sibling.Route.Assignment, other)))
                    return alternate + " has no matching assignment in the composed source.";
                var changed = candidate.Edits.FirstOrDefault(sibling => sibling.Operation == WmlFieldOperation.Set &&
                    SameRange(sibling.Route.Assignment, other));
                file.RecordScenarioField(edit, declared, resolution.ValueText, changed?.RequestedSourceValue ?? otherValue.Text);
            }
        }
        return null;
    }

    private static WmlStaticSourceRange? BooleanInsertionAnchor(WccScenarioFieldRoute route) =>
        route is { Kind: WccScenarioFieldRouteKind.LocalAssignment, Origin: WccScenarioFieldOrigin.Absent }
            ? LiteralClosingLine(route.Owner, route.Source) : null;

    private static WmlStaticSourceRange? LiteralClosingLine(WmlStaticScalarOwner owner, WmlStaticSource source)
    {
        if (owner is not { IsAmended: false, ClosingOrigin: { } closing, ClosingExpansionStack.Count: 0 } ||
            !SameRegionSource(closing.Source, source) || closing.Text != "[/" + owner.TagName + "]") return null;
        var line = closing.StartOffset;
        while (line > 0 && source.Text[line - 1] is not ('\r' or '\n')) line--;
        return closing.Source.Text.AsSpan(line, closing.StartOffset - line).ContainsAnyExcept(' ', '\t')
            ? null : new(closing.Source, line, closing.StartOffset + closing.Length - line);
    }
}
