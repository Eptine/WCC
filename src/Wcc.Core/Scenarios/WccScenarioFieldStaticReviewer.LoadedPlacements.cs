using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private sealed record LoadedScenarioView(WmlStaticScalarProjection Projection, WmlStaticScalarOwner Scenario);

    private static bool HasUnitPresetApplication(WccProjectSourceEditRequest request) =>
        request.UnitInstances.Any(edit => edit.Spec?.Preset is not null || edit.Entry?.Preset is not null);

    private static Dictionary<string, LoadedScenarioView>? GetLoadedScenarioViews(WccScenarioFieldEditSessionState state,
        WccProjectSourceEditRequest request, WccStaticSourceCaptureResult capture, WmlStaticSingleplayerEnvironment environment,
        string closure, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        if (state.ReviewScope != WccScenarioFieldReviewScope.Scenario || state.Plan is not { } plan ||
            state.Owner is not { TagName: "scenario", Parent: null, OpeningOrigin: { } opening } ||
            request.LoadedScenarioContexts.Count != plan.Contexts.Count)
            return RequireContextReview("A complete set of loaded gameplay difficulty views is unavailable for this scenario.");
        var views = new Dictionary<string, LoadedScenarioView>(StringComparer.Ordinal);
        foreach (var loaded in request.LoadedScenarioContexts)
        {
            token.ThrowIfCancellationRequested();
            if (loaded is not { Projection: not null, Capture: not null } ||
                !IsLoadedScenarioEvaluation(loaded.Projection, loaded.Capture, plan, environment) ||
                loaded.Projection.Diagnostics.Count != 0 || loaded.Projection.SourceEvaluation is not { MaskedOriginalEvaluation: null } evaluation ||
                LoadedScalarClosures.GetValue(loaded.Capture, ClosureIdentity) != closure)
                return RequireContextReview("A loaded difficulty view does not belong to the current capture and campaign plan.");
            var matches = loaded.Projection.Owners.Where(owner => SameRange(owner.OpeningOrigin, opening)).Take(2).ToArray();
            if (matches.Length != 1 || matches[0] is not { TagName: "scenario", Parent: null } ||
                OwnerKey(matches[0], null) is not { } key || key != OwnerKey(state.Owner, null) ||
                !views.TryAdd(evaluation.SourceContext!.SemanticKey, new(loaded.Projection, matches[0])))
                return RequireContextReview("The loaded views do not identify one matching scenario in each declared difficulty.");
        }

        var needsBoundMenu = request.SideTopology is not null || request.LeaderAdditions.Count != 0 || HasUnitPresetApplication(request) ||
            request.Fields.Any(field => field.Route.RequiresDeclaredScenarioViews) ||
            request.InitialSettings is { SideFlags.Count: > 0 } ||
            request.InitialSettings?.Events.Any(IsStructuredDialogueReplacement) == true;
        if (needsBoundMenu || state.EntryReview is not null || request.DifficultyFields.Count != 0 || request.StoryEdit is not null || HasNoStructuredOperationsOutsideInitialSettings(request))
        {
            using var menuCheck = diagnostics?.Measure(WccSourceSavePhase.LoadedScenarioMenuCheck);
            var bound = needsBoundMenu ? CurrentScenarioEditMenu(request, state, capture, closure, token) : null;
            if (needsBoundMenu && bound is null)
                return RequireContextReview("The edit needs a current campaign menu with no additional consumer of the scenario source ranges.");
            WccSelectedCampaignEntryAdapter? selected = null;
            if (bound is null && state.EntryReview is { } entry)
                selected = request.LoadedCampaignMenu is { IsComplete: true } catalog && ReferenceEquals(catalog.Capture, capture) &&
                    catalog.Menu.Context.TargetCompatibility == state.Context.TargetCompatibility
                    ? WccSelectedCampaignEntryAdapter.Create(catalog, entry.SelectedEntryIdentity, plan)
                    : WccSelectedCampaignEntryAdapter.Create(capture, entry.SelectedEntryIdentity, plan, token);
            var menu = bound ?? selected?.Catalog.Menu ?? CampaignInitialFieldProjector.Project(capture, plan, token);
            if (!menu.IsComplete)
                return RequireContextReview("The campaign menu could not be evaluated completely. " + menu.Diagnostic);
            if (menu.Projection!.Owners.Any(owner => SameRange(owner.OpeningOrigin, opening)))
                return RequireContextReview("The authored scenario is also active in the campaign menu.");
            if (state.EntryReview is null)
            {
                if (menu.Campaigns.Count != 1) return RequireContextReview("The campaign menu contains multiple or missing campaign entries.");
                if (VerifyCampaignContextPlan(menu.Campaigns[0], plan, capture.EntrySource!, true) is { } reason)
                    return RequireContextReview(reason);
            }
            if (request.StoryEdit is { } story)
            {
                if (menu.Campaigns.Count != 1)
                    return RequireContextReview("The loaded difficulties do not establish whether another campaign entry shares this Story source.");
                var paired = new PairedEvaluation(menu.Projection.SourceEvaluation!, menu.Projection) { CancellationToken = token };
                var baselines = views.ToDictionary(pair => pair.Key,
                    pair => new PairedEvaluation(pair.Value.Projection.SourceEvaluation!, pair.Value.Projection) { CancellationToken = token },
                    StringComparer.Ordinal);
                ValidateStoryBinding(story, state, views[state.Context.SemanticKey].Scenario, capture, paired, baselines);
            }
        }
        return views;

        Dictionary<string, LoadedScenarioView>? RequireContextReview(string reason)
        {
            diagnostics?.RecordLoadedScenarioFallback(reason);
            return null;
        }
    }

    private static string? LoadedUnitPlacementFallback(WccScenarioFieldEditSessionState state, WccProjectComposedFile file,
        IReadOnlyDictionary<string, LoadedScenarioView> views, IReadOnlyDictionary<string, LoadedSourceUses> uses,
        WccStaticSourceCaptureResult capture,
        WccScenarioFieldBatchCandidate? menuCandidate, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        var selected = views[state.Context.SemanticKey];
        var batch = file.Candidate;
        var regions = file.Regions.Where(region => region.UnitInstance is not null).ToArray();
        if (regions.Length != file.Request.UnitInstances.Count)
            return "Each initial unit edit needs its own composed source range.";
        var multipleCuts = batch.Patches.Count(patch => patch.Length != 0 && string.IsNullOrWhiteSpace(patch.ReplacementText)) +
            regions.Count(region => region.UnitInstance is { Entry: { } entry, Spec: { } spec } &&
                entry.DifficultyDefine != spec.DifficultyDefine) > 1;
        var catalog = WccCampaignLocalPresetCatalog.Build(capture, state.Plan);
        ValidatePresetApplicationBindings(file.Request, state, state.Plan, capture, catalog);
        var change = menuCandidate is null ? new WccScenarioFieldSourceChange(batch) : new WccScenarioFieldSourceChange([batch, menuCandidate]);
        foreach (var context in state.Plan!.Contexts)
        {
            var view = views[context.SemanticKey];
            var evaluation = view.Projection.SourceEvaluation!;
            var added = new List<WmlStaticScalarOwner>();
            var replaced = new HashSet<WmlStaticScalarOwner>();
            var layouts = new Dictionary<WmlStaticScalarOwner, WccScenarioUnitInstanceSnapshot>();
            foreach (var region in regions)
            {
                token.ThrowIfCancellationRequested();
                var edit = region.UnitInstance!;
                if (view.Scenario.DirectChildren.Where(edit.Snapshot.SameOwner).Take(2).ToArray() is not [var side] ||
                    side is not { IsAmended: false, HasUnresolvedContributions: false, OpeningOutputOffset: { } start,
                        ClosingOutputOffset: { } end, OpeningExpansionStack.Count: 0, ClosingExpansionStack.Count: 0,
                        OpeningOrigin: { } opening, ClosingOrigin: { } closing } ||
                    LiteralClosingLine(side, batch.Source) is not { } line)
                    return "The unit's side or initial unit layout differs in " + context.DisplayName + ".";
                if (!layouts.TryGetValue(side, out var layout))
                    layouts.Add(side, layout = WccScenarioUnitInstancePlanner.Read(state.Source, side, state.Plan, view.Projection, catalog.Entries));
                if (ReferenceEquals(view, selected))
                {
                    var patch = ValidateUnitInstanceBinding(edit, state, view.Scenario, side, view.Projection, capture, layout);
                    if (!MatchesComposedPlacement(edit, region, patch, batch, opening, line, token))
                        return "An initial unit edit does not occupy its exact composed source range on the intended side.";
                }
                else if (!WccScenarioUnitInstancePlanner.SameLayoutInContext(edit.Snapshot, layout, edit.Entry, context))
                    return "The unit's side or initial unit layout differs in " + context.DisplayName + ".";
                var output = end - (closing.StartOffset - line.StartOffset);
                if (output <= start || evaluation.Text[output - 1] is not ('\r' or '\n') ||
                    !uses[context.SemanticKey].HasOnlyDirectOutput(line, output))
                    return "The unit placement line is shared with another output in " + context.DisplayName + ".";
                WmlStaticScalarOwner? unit;
                if (edit.Entry is { } original)
                {
                    if (layout.Entries.Where(entry => SameRange(entry.Range, original.Range)).Take(2).ToArray() is not [var existing] ||
                        !uses[context.SemanticKey].HasOnlyExistingUnitOutput(region, existing, start, end, context, multipleCuts, token) ||
                        !TryReadLoadedUnitEdit(region, existing, side, evaluation, change, token, diagnostics, out unit))
                        return "The existing preset unit or its replacement needs contextual review in " + context.DisplayName + ".";
                    if (existing.Owner is { } previous) replaced.Add(previous);
                }
                else if (!TryReadLoadedUnitAddition(region, closing, evaluation, change, token, diagnostics, out unit))
                    return "The preset or literal unit insertion needs contextual review of its active fields in " + context.DisplayName + ".";
                if (unit is null) continue;
                ValidateMapPlacement(view.Scenario, edit.Spec!);
                added.Add(unit);
            }
            ValidatePlacementIdsWithAdditions(file, view.Scenario, evaluation, added, replaced);
            var types = added.Select(unit => WccScenarioFieldValueCodec.DecodeLiteral(unit.GetKnownValue("type")))
                .ToHashSet(StringComparer.Ordinal);
            ValidateLoadedPlacementTypes(view, context, types, token);
        }
        return null;
    }

    private static bool MatchesComposedPlacement(WccScenarioUnitInstanceEdit edit, WccProjectAuthorizedRegion region,
        WccScenarioFieldSourcePatch patch, WccScenarioFieldBatchCandidate batch, WmlStaticSourceRange opening,
        WmlStaticSourceRange closingLine, CancellationToken token)
    {
        var after = region.After.Text;
        if (patch.Start != region.Before.StartOffset || patch.Length != region.Before.Length || patch.ReplacementText != after ||
            batch.MapRange(opening) is not { } mappedOpening || mappedOpening.Text != opening.Text ||
            batch.MapRange(closingLine) is not { } mappedClose || mappedClose.Text != closingLine.Text ||
            region.After.StartOffset < mappedOpening.StartOffset + mappedOpening.Length ||
            region.After.StartOffset + region.After.Length > mappedClose.StartOffset) return false;
        if (edit.Entry is not { } entry)
            return region.Before.Length == 0 && region.Before.StartOffset == edit.Snapshot.InsertionOffset &&
                closingLine.StartOffset == region.Before.StartOffset && (after.EndsWith('\n') || after.EndsWith('\r')) &&
                region.After.StartOffset > 0 && batch.CandidateSource.Text[region.After.StartOffset - 1] is ('\r' or '\n');
        var before = region.Before.Text;
        if (!SameRange(entry.Range, region.Before) || !SameRange(batch.MapRange(region.Before), region.After) ||
            !BlockOnOwnLines(region.Before, token) || !BlockOnOwnLines(region.After, token) ||
            WccScenarioEventSourcePlanner.HasUnsafeControls(before) ||
            region.After.Length == 0 && WmlMultipleAssignmentSyntax.RemovalMayJoinOperands(batch.CandidateSource.Text,
                region.After.StartOffset, region.After.StartOffset, token)) return false;
        if (entry.DifficultyDefine is null) return SameRange(entry.Range, entry.UnitRange);
        // The physical scope reader identifies the difficulty. Only its two directives and
        // whitespace may surround this wrapper. Another helper or directive needs full review.
        var scan = WmlAuthoredStructureScanner.Scan(before, token);
        if (scan.Problem is not null || scan.Directives is not [{ Name: "ifdef", Line: 0 }, { Name: "endif" } finish]) return false;
        var start = entry.UnitRange.StartOffset - region.Before.StartOffset;
        var end = start + entry.UnitRange.Length;
        var firstEnd = scan.Lines[0].EndOffsetExclusive;
        var lastStart = scan.Lines[finish.Line].StartOffset;
        return firstEnd <= start && end <= lastStart &&
            before.AsSpan(firstEnd, start - firstEnd).Trim().IsEmpty &&
            before.AsSpan(end, lastStart - end).Trim().IsEmpty;
    }

    private static void ValidateLoadedPlacements(WccScenarioFieldEditSessionState state, WccProjectComposedFile file,
        IReadOnlyDictionary<string, LoadedScenarioView> views, WccStaticSourceCaptureResult capture, CancellationToken token)
    {
        var selected = views[state.Context.SemanticKey];
        foreach (var edit in file.Request.UnitInstances)
        {
            var side = selected.Scenario.DirectChildren.SingleOrDefault(edit.Snapshot.SameOwner)
                ?? throw new InvalidOperationException("An initial unit has no exact current parent side.");
            ValidateUnitInstanceBinding(edit, state, selected.Scenario, side, selected.Projection, capture);
        }

        foreach (var context in state.Plan!.Contexts)
        {
            token.ThrowIfCancellationRequested();
            var view = views[context.SemanticKey];
            var replaced = new HashSet<WmlStaticScalarOwner>();
            var addedIds = new List<string>();
            var requestedTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edit in file.Request.UnitInstances)
            {
                var side = view.Scenario.DirectChildren.SingleOrDefault(edit.Snapshot.SameOwner)
                    ?? throw new InvalidOperationException("An initial unit has no exact parent side in " + context.DisplayName + ".");
                var fresh = WccScenarioUnitInstancePlanner.Read(state.Source, side, state.Plan, view.Projection, edit.Snapshot.Presets);
                if (!WccScenarioUnitInstancePlanner.SameLayoutInContext(edit.Snapshot, fresh, edit.Entry, context))
                    throw new InvalidOperationException("Initial unit ownership differs between difficulties; use RAW for generated layouts.");
                if (edit.Entry is { } old && fresh.Entries.Single(entry => SameRange(entry.Range, old.Range)).Owner is { } previous)
                    replaced.Add(previous);
                if (edit.Spec is not { } spec || spec.DifficultyDefine is not null && spec.DifficultyDefine != context.DifficultyDefine) continue;
                requestedTypes.Add(spec.Values["type"]);
                ValidateMapPlacement(view.Scenario, spec);
                if (spec.Values.GetValueOrDefault("id") is { Length: > 0 } id) addedIds.Add(id);
            }
            ValidateLoadedPlacementTypes(view, context, requestedTypes, token);
            ValidatePhysicalPlacementIds(InitialUnitOwners(view.Scenario).Where(unit => !replaced.Contains(unit)), addedIds);
        }
    }

    private static void ValidateLoadedPlacementTypes(LoadedScenarioView view, WmlEvaluationContext context,
        IReadOnlySet<string> requestedTypes, CancellationToken token)
    {
        if (view.Projection.FindDuplicateRegisteredUnitType(requestedTypes, token) is { } type)
            throw new InvalidOperationException("Unit type '" + type + "' is not uniquely registered in " +
                context.DisplayName + ": the loaded campaign contains two active declarations.");
    }

    private static void ValidateComposedPlacements(WccProjectComposedFile file, WmlStaticScalarOwner scenario,
        PairedEvaluation baseline, PairedEvaluation proposed, WmlEvaluationContext context, WccScenarioFieldSourceChange change,
        WccStaticSourceCaptureResult capture, WmlStaticSingleplayerEnvironment environment,
        Dictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange> definitions, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        // The caller has already compared the actual physical batch's retained
        // failures in a partial context. A complete baseline still requires complete output.
        if (!baseline.Projection.HasOnlyLocalInvocationFailures)
        {
            if (file.Request.InitialSettings?.Events.Any(edit => edit.IsRawText) == true &&
                (!proposed.Evaluation.IsComplete || proposed.Projection.Diagnostics.Count != 0))
                throw new InvalidOperationException("The composed RAW event and placed units could not be checked together. Resolve the reported WML or save the placement before applying the RAW event edit." +
                    CompletenessDiagnosticDetail(proposed, context, "Proposed scenario"));
            RequireComplete(proposed, context, "Proposed scenario");
        }
        var before = FindPlacementOwner(baseline.Projection, scenario, null);
        var after = FindPlacementOwner(proposed.Projection, scenario, change);
        if (before is null || after is null)
            throw new InvalidOperationException("The placed units have no unique scenario in " + context.DisplayName + ".");
        foreach (var edit in file.Candidate.Edits)
        {
            var oldOwner = FindPlacementOwner(baseline.Projection, edit.Route.Owner, null);
            var newOwner = FindPlacementOwner(proposed.Projection, edit.Route.Owner, change);
            if (oldOwner is null || newOwner is null) throw new InvalidOperationException("A field has no unique owner in " + context.DisplayName + ".");
            ValidateProjectField(edit, oldOwner, newOwner, proposed.Evaluation, context);
        }
        using (diagnostics?.Measure(WccSourceSavePhase.RegionValidation))
        {
            ValidateLoadedInitialSettings(file, baseline, proposed, before, after, context, change, definitions);
            ValidateProjectUnitInstances(file, baseline, proposed, before, after, context, change, capture, environment);
        }
    }

    private static WmlStaticScalarOwner? FindPlacementOwner(WmlStaticScalarProjection projection, WmlStaticScalarOwner original,
        WccScenarioFieldSourceChange? change)
    {
        var opening = original.OpeningOrigin;
        if (opening is null || OwnerKey(original, change) is not { } key) return null;
        var mapped = change is null ? opening : change.MapRange(opening);
        var matches = projection.Owners.Where(owner => owner.TagName == original.TagName && SameRange(owner.OpeningOrigin, mapped) &&
            OwnerKey(owner, null) == key).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
