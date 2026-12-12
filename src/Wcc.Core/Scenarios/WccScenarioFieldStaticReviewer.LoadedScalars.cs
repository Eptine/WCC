using System.Globalization;
using System.Runtime.CompilerServices;
using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>A scalar route from a loaded campaign. The writer checks its inputs again.</summary>
public sealed class WccLoadedScenarioScalarBinding
{
    internal WccLoadedScenarioScalarBinding(WccScenarioFieldRoute original, WmlStaticSourceRange scenarioOpening,
        string closure, WmlCampaignEvaluationPlan plan, string? entry, bool requiresDeclaredScenarioViews,
        WccScenarioDifficultyMacroContract? macroContract)
        => (Original, ScenarioOpening, Closure, Plan, Entry, RequiresDeclaredScenarioViews, MacroContract) =
            (original, scenarioOpening, closure, plan, entry, requiresDeclaredScenarioViews, macroContract);

    internal WccScenarioFieldRoute Original { get; }
    internal WmlStaticSourceRange ScenarioOpening { get; }
    internal string Closure { get; }
    internal WmlCampaignEvaluationPlan Plan { get; }
    internal string? Entry { get; }
    internal bool RequiresDeclaredScenarioViews { get; }
    internal WccScenarioDifficultyMacroContract? MacroContract { get; }

    public static WccScenarioFieldRoute Bind(WccScenarioFieldRoute route, WmlStaticScalarProjection projection,
        WccStaticSourceCaptureResult capture, WmlCampaignEvaluationPlan plan, WccCampaignEntry? entry = null) =>
        WccScenarioFieldStaticReviewer.BindLoadedScalar(route, projection, capture, plan, entry);
}

internal static partial class WccScenarioFieldStaticReviewer
{
    private static readonly ConditionalWeakTable<WccStaticSourceCaptureResult, string> LoadedScalarClosures = new();

    internal static WccScenarioFieldRoute BindLoadedScalar(WccScenarioFieldRoute route, WmlStaticScalarProjection projection,
        WccStaticSourceCaptureResult capture, WmlCampaignEvaluationPlan plan, WccCampaignEntry? entry)
    {
        var insertion = route is { Kind: WccScenarioFieldRouteKind.LocalAssignment, Origin: WccScenarioFieldOrigin.Absent, CanInsert: true };
        if (route.CompositeAssignment is not null || (insertion ? route.Owner.ClosingOrigin : route.Target) is not { } token ||
            route.Owner.TagName == "side" && route.Key == "side" ||
            !WccScenarioFieldValueCodec.TryGetDefinition(route.Owner.TagName, route.Key, out var field) ||
            !(field.Kind == ScenarioInitialFieldKind.Integer && route.Kind is (WccScenarioFieldRouteKind.DirectToken or WccScenarioFieldRouteKind.ScalarArgument) &&
                IsIntegerToken(token.Text) ||
                field is { Kind: ScenarioInitialFieldKind.Boolean, OwnerScope: ScenarioInitialFieldOwnerScope.Scenario or ScenarioInitialFieldOwnerScope.Side } &&
                (insertion || route is { Kind: WccScenarioFieldRouteKind.DirectToken, Assignment: not null, CanSet: true } &&
                WccScenarioFieldValueCodec.IsSupportedResolvedValue(field, token.Text))) ||
            !WmlStaticSingleplayerEnvironment.TryCreate(capture.CoreVersion, out var environment) ||
            !IsLoadedScenarioEvaluation(projection, capture, plan, environment!) ||
            projection.SourceEvaluation!.SourceContext is not { } context || context.SemanticKey != route.ContextSemanticKey ||
            entry is not null && (!ReferenceEquals(entry.SourceCapture, capture) || !ReferenceEquals(entry.Plan, plan))) return route;
        var scenario = route.Owner.TagName == "side" ? route.Owner.Parent : route.Owner;
        if (scenario is not { TagName: "scenario", Parent: null, OpeningOrigin: { } opening } ||
            !WccScenarioFieldRouteAnalyzer.SameSource(opening.Source, route.Source) ||
            !InsidePhysicalScenario(opening, token) ||
            !ReferenceEquals(scenario, route.Owner) && !CheckLiteralScope(route.Owner) ||
            !projection.Owners.Where(owner => owner.TagName == "scenario" && SameRange(owner.OpeningOrigin, opening))
                .Take(2).SequenceEqual([scenario]) ||
            !ReferenceEquals(scenario, route.Owner) && !scenario.DirectChildren.Where(owner => owner.TagName == "side" &&
                SameRange(owner.OpeningOrigin, route.Owner.OpeningOrigin)).Take(2).SequenceEqual([route.Owner]) ||
            !EquivalentRoute(route, WccScenarioFieldRouteAnalyzer.Analyze(route.Owner, route.Key, route.Source, context))) return route;
        WccScenarioDifficultyMacroContract? contract = null;
        if (route.Kind == WccScenarioFieldRouteKind.ScalarArgument &&
            (!WccScenarioDifficultyFieldPlanner.TryReadMacroValues(route.Source, route.Owner, route.Key, plan, out contract, out _) ||
             !contract.Slots.Any(slot => slot.ContextSemanticKey == context.SemanticKey &&
                 slot.ArgumentIndex == route.ArgumentIndex && SameRange(slot.Argument, token)))) return route;
        var closure = LoadedScalarClosures.GetValue(capture, ClosureIdentity);
        return route with { LoadedScalar = new(route, opening, closure, plan, entry?.Identity, field.Kind == ScenarioInitialFieldKind.Boolean, contract) };

        bool CheckLiteralScope(WmlStaticScalarOwner owner) =>
            owner.OpeningOrigin is { } start && owner.ClosingOrigin is { } end &&
            start.Text == "[" + owner.TagName + "]" && WccScenarioFieldRouteAnalyzer.SameSource(start.Source, route.Source) &&
            WccScenarioFieldRouteAnalyzer.SameSource(end.Source, route.Source) &&
            token.StartOffset >= start.StartOffset + start.Length && (insertion ? SameRange(token, end) : token.StartOffset + token.Length <= end.StartOffset);
    }

    private static bool IsLoadedScenarioEvaluation(WmlStaticScalarProjection projection, WccStaticSourceCaptureResult capture,
        WmlCampaignEvaluationPlan plan, WmlStaticSingleplayerEnvironment environment) =>
        capture.IsCaptureComplete && capture.EntrySource is { } main && PathComparer.Equals(main.Path, plan.CampaignMainSourcePath) &&
        main.ContentHash == plan.CampaignMainTextHash && projection.SourceEvaluation is { IsComplete: true, SourceContext: { } context,
            SourceInputs: { IsInitialEnvironmentComplete: true } inputs, SourceEntry: { } root } &&
        inputs.UsesResolver(capture.IncludeResolver) && WccScenarioFieldRouteAnalyzer.SameSource(root, main) &&
        plan.Contexts.Any(value => value.SemanticKey == context.SemanticKey) &&
        inputs.PreludeSources.Select(source => (source.Path, source.ContentHash))
            .SequenceEqual(capture.PreludeSources.Prepend(environment.DefinitionsSource).Select(source => (source.Path, source.ContentHash))) &&
        inputs.KnownUndefinedSymbols.ToHashSet(StringComparer.Ordinal).SetEquals(plan.Difficulties.Select(item => item.Define)
            .Concat(["EDITOR", "MULTIPLAYER"]).Where(symbol => !context.DefinedSymbols.Contains(symbol)));

    private static bool InsidePhysicalScenario(WmlStaticSourceRange opening, WmlStaticSourceRange target)
    {
        // [+scenario] may contribute the evaluated owner's closing location.
        // The original literal block is the source boundary for an edit.
        var structure = WmlAuthoredStructureScanner.Scan(opening.Source.Text);
        return structure.Problem is null && WmlBlockScanner.FindTopLevelBlockSpans(structure.MaskedText)
            .Any(span => span.TagName == "scenario" && span.StartIndex == opening.StartOffset &&
                target.StartOffset >= span.StartIndex + opening.Length &&
                target.StartOffset + target.Length <= span.EndIndexExclusive);
    }

    private static bool IsIntegerToken(string? value) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);

    private static bool CanUseLoadedScalars(WccScenarioFieldEditSessionState state,
        IReadOnlyList<WccScenarioFieldEditProposal> fields, string closure, CancellationToken token, bool withDeclaredViews = false)
    {
        if (state.ReviewScope != WccScenarioFieldReviewScope.Scenario || fields.Count == 0 ||
            fields.Any(field => !field.Route.CanUseLoadedScalarOperation(field.Operation, field.ValueInputKind) || (field.Route.RequiresDeclaredScenarioViews
                    ? !withDeclaredViews || !WccScenarioFieldValueCodec.TryGetDefinition(field.Route.Owner.TagName, field.Route.Key, out var definition) ||
                        field.Operation != WmlFieldOperation.Remove && WccScenarioFieldValueCodec.ValidateInput(definition, field.RequestedValue) is not null
                    : !IsIntegerToken(field.RequestedValue)))) return false;
        foreach (var field in fields)
        {
            token.ThrowIfCancellationRequested();
            var route = field.Route;
            var binding = route.LoadedScalar!;
            var scenario = state.Owner.TagName == "side" ? state.Owner.Parent : state.Owner;
            if (!ReferenceEquals(binding.Plan, state.Plan) || binding.Entry != state.EntryReview?.SelectedEntryIdentity ||
                scenario?.TagName != "scenario" || !SameRange(binding.ScenarioOpening, scenario.OpeningOrigin) ||
                !ReferenceEquals(binding.Original.Owner, route.Owner) || !EquivalentRoute(binding.Original, route) ||
                !WccScenarioFieldRouteAnalyzer.SameSource(state.Source, route.Source) || binding.Closure != closure)
                throw new InvalidOperationException("The source, difficulty scope or helper used by this field changed. Refresh its source before saving.");
        }
        return true;
    }

    internal static bool SupportsLoadedScenarioRequest(WccProjectSourceEditRequest request, WccSourceSaveDiagnosticCollector? diagnostics = null)
    {
        var placements = request.UnitInstances.Count != 0;
        var presetPlacements = HasUnitPresetApplication(request);
        var conversions = request.DifficultyFields.Count != 0;
        var settingsOnly = request.InitialSettings is not null && HasNoStructuredOperationsOutsideInitialSettings(request);
        var story = request.StoryEdit;
        var leaders = request.LeaderAdditions.Count != 0;
        var topology = request.SideTopology;
        if (request.Fields.FirstOrDefault(item => item.Route.LoadedScalar is null) is { Route: var unbound })
        {
            diagnostics?.RecordLoadedScenarioFallback($"The loaded scenario has no checked field binding for [{unbound.Owner.TagName}] {unbound.Key} ({unbound.Kind}).");
            return false;
        }
        if ((!placements && !conversions && !leaders && topology is null && !settingsOnly && story is null && request.Fields.Count == 0) ||
            request.RawPatches.Count != 0 ||
            request.CampaignStructure is not null || request.CampaignCredits is not null ||
            topology is { AddedCount: > 0, Removals.Count: > 0 } or { AddedCount: 0, Removals.Count: 0 } ||
            placements && (leaders || topology?.Additions.Any(side => side.Preset is not null) == true) ||
            request.PresetStorage is not null || request.ScenarioCreation is not null ||
            request.UnitTypeCreation is not null || request.UnitTypeUpdate is not null ||
            story is not null && (story.DefinitionCandidate is not null || story.Snapshot.DefinitionBinding is not null ||
                !story.Snapshot.SupportsTopologyEditing || story.Uploads.Count != 0) ||
            request.PackageEdit is not null || presetPlacements &&
                (topology is not null || request.UnitInstances.Any(edit =>
                    edit.Kind != WccScenarioUnitInstanceEditKind.Add && edit.Entry?.Preset is null))) return false;
        if (request.InitialSettings is not { } pending) return true;
        if ((leaders || topology is not null || presetPlacements || pending.SideFlags.Count != 0) && !pending.Events.All(IsStructuredDialogueReplacement))
        {
            diagnostics?.RecordLoadedScenarioFallback("The pending event edits require a contextual check alongside leader, side, preset-unit or flag changes.");
            return false;
        }
        if (pending.Events.Any(IsStructuredDialogueReplacement)) return pending.Events.All(IsStructuredDialogueReplacement);
        return pending.Events.All(edit => edit is { IsRawText: true, Kind: WccScenarioEventSourceEditKind.ReplaceLiteral,
                Target: not null, EventText: not null } ||
            settingsOnly && edit is { IsRawText: true, Kind: WccScenarioEventSourceEditKind.AddLiteral, Target: null, EventText: not null });
    }

    private static WccProjectPreparedReview? TryReviewLoadedScenarioProject(
        IReadOnlyList<WccScenarioFieldEditSessionState> states,
        IReadOnlyList<WccProjectSourceEditRequest> requests, WccStaticSourceCaptureResult capture,
        WmlStaticSingleplayerEnvironment environment,
        CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics, bool checkScalarConsumers = false,
        WccScenarioFieldBatchCandidate? menuCandidate = null)
    {
        if (requests.Count != 1 || states.Count != 1 || !SupportsLoadedScenarioRequest(requests[0],
                states[0].ReviewScope == WccScenarioFieldReviewScope.Scenario ? diagnostics : null)) return null;
        var request = requests[0];
        var placements = request.UnitInstances.Count != 0;
        var presetPlacements = HasUnitPresetApplication(request);
        var conversions = request.DifficultyFields.Count != 0;
        var settingsOnly = request.InitialSettings is not null && HasNoStructuredOperationsOutsideInitialSettings(request);
        var closure = ProjectClosureIdentity(capture, diagnostics);
        var state = states[0];
        var scenario = state.Owner.TagName == "side" ? state.Owner.Parent : state.Owner;
        if (scenario is not { TagName: "scenario", Parent: null, OpeningOrigin: { } opening } ||
            !WccScenarioFieldRouteAnalyzer.SameSource(opening.Source, request.Source) ||
            request.Fields.Count > 0 && !CanUseLoadedScalars(state, request.Fields, closure, token, withDeclaredViews: true)) return null;
        var dialogue = request.InitialSettings?.Events.Any(IsStructuredDialogueReplacement) == true;
        var flags = request.InitialSettings is { SideFlags.Count: > 0 };
        var leaders = request.LeaderAdditions.Count != 0;
        var sideTopology = request.SideTopology is not null;
        checkScalarConsumers |= dialogue || flags || leaders || sideTopology || presetPlacements || request.Fields.Any(field => field.Route.RequiresDeclaredScenarioViews);
        var needsViews = checkScalarConsumers || placements || conversions || settingsOnly || request.StoryEdit is not null || request.LoadedScenarioContexts.Count != 0 ||
            request.InitialSettings is { Music: not null } or { Schedule: not null };
        var loaded = needsViews ? GetLoadedScenarioViews(state, request, capture, environment, closure, token, diagnostics) : null;
        if (needsViews && loaded is null) return null;
        if (conversions && LoadedDifficultyFieldReviewFallback(state, request, loaded!, capture, token) is { } conversionFallback)
            return RequireContextReview(conversionFallback);
        var settings = request.InitialSettings;
        ScenarioInitialMusicProjection? ordinaryPlaylist = null;
        if (settings is not null)
        {
            if (!IsExactProjectScenarioRange(request.Source, opening, settings.ScenarioRange))
                throw new InvalidOperationException("The draft no longer identifies the same physical scenario.");
            if (settings.Music is not null || settings.Schedule is not null)
            {
                var selected = loaded![state.Context.SemanticKey].Projection;
                if (settings.SourceTextDomain != WmlTextDomainCapture.BeforeOffset(request.Source.Text, opening.StartOffset))
                    return RequireContextReview("The settings text domain differs from the one at the authored scenario opening.");
                if (settings.CapturedContext is { } context)
                {
                    if (!ReferenceEquals(context.Projection, selected) || !context.Matches(settings.ScenarioRange))
                        return RequireContextReview("The settings draft no longer matches the source and difficulty views available for Save.");
                }
                else
                {
                    var musicReview = FindLoadedPlaylistArgumentSource(settings, loaded.Values, token);
                    if (musicReview.ContextProblem is { } problem) return RequireContextReview(problem);
                    ordinaryPlaylist = musicReview.Playlist;
                    if (ordinaryPlaylist is null)
                    {
                        if (settings.TryWithCapturedProjection(selected) is not { } bound)
                            return RequireContextReview("The loaded scenario cannot verify the playlist or schedule from its authored entries or its bounded settings projection.");
                        settings = bound;
                    }
                }
            }
        }
        // The transaction keeps only the composed recipe. The wider loaded contexts
        // are consumed during review and need not be held alive by its ticket.
        var file = WccProjectSourceEditComposer.ComposeForReview(new(request.Source, request.Fields, settings,
            difficultyFields: request.DifficultyFields, sideTopology: request.SideTopology, leaderAdditions: request.LeaderAdditions)
            { UnitInstances = request.UnitInstances, StoryEdit = request.StoryEdit },
            allowUnchanged: false, ordinaryPlaylist);
        var uses = dialogue || flags || leaders || sideTopology || presetPlacements ? loaded!.ToDictionary(pair => pair.Key,
            pair => new LoadedSourceUses(pair.Value.Projection.SourceEvaluation!, file.Candidate.Source), StringComparer.Ordinal) : null;
        if (sideTopology && LoadedSideTopologyReviewFallback(file, state, loaded!, uses!, capture, token) is { } sideFallback)
            return RequireContextReview(sideFallback);
        if (leaders && LoadedLeaderReviewFallback(file, state, loaded!, uses!, token) is { } leaderFallback)
            return RequireContextReview(leaderFallback);
        if (flags && LoadedFlagReviewFallback(file, loaded!, uses!, capture, menuCandidate, token) is { } flagFallback)
            return RequireContextReview(flagFallback);
        if (dialogue && LoadedDialogueReviewFallback(file, loaded!, state.Plan!, uses!, token) is { } dialogueFallback)
            return RequireContextReview(dialogueFallback);
        if (checkScalarConsumers || file.Candidate.Edits.Count != 0)
        {
            if (loaded is not null && (checkScalarConsumers || !file.Regions.Any(region => RegionMayChangePreprocessorInputs(region, token, presetPlacements))))
            {
                if (LoadedScenarioScalarReviewFallback(file, loaded, state.Plan!, token, uses, allowNumericHelpers: !checkScalarConsumers) is { } scalarFallback)
                    return RequireContextReview(scalarFallback);
            }
            else if (loaded is null)
            {
                // The narrow integer binding checks the selected physical token or argument.
                // Unobserved difficulties have no row in this receipt.
                foreach (var context in state.Plan!.Contexts)
                    foreach (var edit in file.Candidate.Edits.Where(edit => edit.Route.ContextSemanticKey == context.SemanticKey))
                        file.RecordScenarioField(edit, context, edit.Route.Value, edit.RequestedSourceValue);
            }
            else file.RecordPhysicalScenarioFields();
        }
        if ((leaders || sideTopology) && AppliedPresets(request).Any())
        {
            ValidatePresetApplicationBindings(request, state, state.Plan, capture);
            if (LoadedPresetApplicationFallback(file, loaded!, menuCandidate, token, diagnostics) is { } presetFallback)
                return RequireContextReview(presetFallback);
        }
        if (request.StoryEdit is { } story &&
            LoadedStoryReviewFallback(file, story, loaded!, token) is { } storyFallback)
            return RequireContextReview(storyFallback);
        if (settings?.CapturedContext is { } selectedSettings && (settings.Music is not null || settings.Schedule is not null) &&
            LoadedSettingsReviewFallback(file, settings, selectedSettings, loaded!.Values, capture, environment,
                state.Plan!, token, diagnostics) is { } settingsFallback) return RequireContextReview(settingsFallback);
        foreach (var edit in request.DifficultyFields)
            ValidateConvertedValues(file, edit, WccScenarioDifficultyFieldPlanner.ReadComposedLiteralField(file.Candidate, edit.Snapshot));
        if (placements)
        {
            using var review = diagnostics?.Measure(WccSourceSavePhase.LoadedPlacementReview);
            if (presetPlacements)
            {
                if (LoadedUnitPlacementFallback(state, file, loaded!, uses!, capture, menuCandidate, token, diagnostics) is { } reason)
                    return RequireContextReview(reason);
            }
            else ValidateLoadedPlacements(state, file, loaded!, capture, token);
            diagnostics?.Add(WccSourceSaveCount.LoadedPlacementContexts, loaded!.Count);
        }
        if (conversions) diagnostics?.Add(WccSourceSaveCount.LoadedDifficultyFieldContexts, loaded!.Count);
        if (settingsOnly || settings?.Music is not null || settings?.Schedule is not null)
            diagnostics?.Add(WccSourceSaveCount.LoadedSettingsContexts, loaded!.Count);
        return new(new([file.FileResult(closure)]), [file], closure, [ScopeIdentity(state)]);

        WccProjectPreparedReview? RequireContextReview(string reason)
        {
            diagnostics?.RecordLoadedScenarioFallback(reason);
            return null;
        }
    }
}
