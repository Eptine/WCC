using Wcc.Core.Library;
using Wcc.Core.Wml;
using Wcc.Core.Wml.Checking;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static string? LoadedSettingsReviewFallback(WccProjectComposedFile file, WccScenarioInitialSettingsEdit settings,
        ScenarioInitialSettingsCapturedContext selected, IEnumerable<LoadedScenarioView> views, WccStaticSourceCaptureResult capture,
        WmlStaticSingleplayerEnvironment environment, WmlCampaignEvaluationPlan plan, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        var definitions = new Dictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange>();
        CaptureSettingsDefinitions(settings.Definitions, capture, definitions, token);
        var change = new WccScenarioFieldSourceChange(file.Candidate);
        var regions = file.Regions.Where(IsSettingsRegion).ToArray();
        var typedCalls = regions.SelectMany(region => WmlMacroInvocationSyntaxScanner.Scan(region.After.Text)
            .Where(call => !call.IsInsideMacroDefinition)
            .Select(call => new WmlStaticSourceRange(region.After.Source,
                region.After.StartOffset + call.Span.StartOffset, call.Span.Length))).ToHashSet();
        var settingsOnly = new WccScenarioInitialSettingsEdit(settings.ScenarioRange, settings.Definitions,
            settings.SourceTextDomain, settings.Music, settings.Schedule);
        foreach (var view in views)
        {
            token.ThrowIfCancellationRequested();
            var evaluation = view.Projection.SourceEvaluation!;
            ValidateProjectActiveDefinitions(new(evaluation, view.Projection) { CancellationToken = token },
                regions, false, settings, definitions, change);
            if (typedCalls.Count > 0 && !CheckLoadedSettingsBindings(settings, definitions, typedCalls, change,
                    capture, environment, plan, evaluation.SourceContext!, token, diagnostics))
                return "A typed playlist or schedule call does not identify its selected provider in " + evaluation.SourceContext!.DisplayName + ".";
            if (ReferenceEquals(view.Projection, selected.Projection)) continue;
            if (settingsOnly.TryWithCapturedProjection(view.Projection) is not { } otherSettings)
                return "A declared difficulty has no complete captured view of the authored initial settings.";
            var other = WccProjectSourceEditComposer.ComposeForReview(new(file.Request.Source, initialSettings: otherSettings), allowUnchanged: true);
            if (!regions.Select(Patch).SequenceEqual(other.Regions.Where(IsSettingsRegion).Select(Patch)))
                return "The initial settings identify different source edits in the declared difficulties.";
        }
        return null;

        static bool IsSettingsRegion(WccProjectAuthorizedRegion region) => region.Kind is "Music" or "Schedule";
        static (int, int, string) Patch(WccProjectAuthorizedRegion region) => (region.Before.StartOffset, region.Before.Length, region.After.Text);
    }

    private static bool CheckLoadedSettingsBindings(WccScenarioInitialSettingsEdit settings,
        IReadOnlyDictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange> definitions, HashSet<WmlStaticSourceRange> calls,
        WccScenarioFieldSourceChange change, WccStaticSourceCaptureResult capture, WmlStaticSingleplayerEnvironment environment,
        WmlCampaignEvaluationPlan plan, WmlEvaluationContext context, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        using var measurement = diagnostics?.Measure(WccSourceSavePhase.LoadedSettingsBindingCheck);
        var undefined = plan.Difficulties.Select(row => row.Define).Concat(["EDITOR", "MULTIPLAYER"]).Where(symbol => !context.IsDefined(symbol)).ToArray();
        var request = new WmlStaticEvaluationRequest(change.Substitute(capture.EntrySource!), context,
            capture.PreludeSources.Prepend(environment.DefinitionsSource).Select(change.Substitute).ToArray(),
            undefined, true, new CandidateResolver(capture.IncludeResolver, change), WmlStaticEvaluationLimits.Campaign);
        var result = new WmlStaticEvaluator().CheckBindings(request, calls, false, token, includeNestedBindings: true);
        var remaining = new HashSet<WmlStaticSourceRange>(calls);
        var providers = new ProjectActiveDefinitionValidation(settings, definitions, change, true, diagnostics);
        foreach (var call in result.Invocations)
        {
            if (call.InvocationOrigins is [var origin] && calls.Contains(origin))
            {
                if (!remaining.Remove(origin) || call.SelectedExpansion is null) return false;
            }
            else if (call.Outcome == WmlStaticInvocationOutcome.Parameter) continue;
            if (call.Outcome != WmlStaticInvocationOutcome.Expanded || call.Definition is not { } active ||
                !providers.IsAllowed(new(call.Name, active, call.InvocationOrigins))) return false;
        }
        // Only typed calls must finish; a separate RAW event may intentionally mention a future helper.
        return remaining.Count == 0;
    }

    private static void ValidateLoadedInitialSettings(WccProjectComposedFile file,
        PairedEvaluation baseline, PairedEvaluation proposed, WmlStaticScalarOwner before, WmlStaticScalarOwner after,
        WmlEvaluationContext context, WccScenarioFieldSourceChange change,
        IReadOnlyDictionary<WmlMacroExpansionDefinition, WmlStaticSourceRange> definitionRanges)
    {
        if (file.Request.InitialSettings is not { } settings || settings.Music is null && settings.Schedule is null) return;
        if (settings.CapturedContext is null)
            throw new InvalidOperationException("Initial settings need a captured scenario to verify the playlist or schedule.");

        var regions = file.Regions.Where(region => region.Kind is "Music" or "Schedule").ToArray();
        var previousResources = new HashSet<(string Folder, string Value)>();
        var requestedResources = new HashSet<(string Folder, string Value)>();
        ValidateCapturedInitialSettings(file, baseline, proposed, context, change, definitionRanges, previousResources, requestedResources);
        ValidateRepresentedInitialSource(baseline, before, settings);
        ValidateView(baseline, before, false);
        ValidateView(proposed, after, true);
        requestedResources.ExceptWith(previousResources);
        ValidateInitialSettingsResources(requestedResources, proposed, context);

        void ValidateView(PairedEvaluation view, WmlStaticScalarOwner scenario, bool candidate)
        {
            foreach (var region in regions)
                if (view.Projection.HasOmittedOwnerOutputOverlap(view.GetProjectRegionSpans(candidate ? region.After : region.Before)))
                    throw new InvalidOperationException("The playlist or schedule also changes a unit registration.");
            ValidateProjectActiveDefinitions(view, regions, candidate, settings, definitionRanges, change);
            ValidateProjectRegions(view, regions, candidate, scenario, settings);
        }
    }

    private static void ValidateInitialSettingsResources(HashSet<(string Folder, string Value)> resources,
        PairedEvaluation proposed, WmlEvaluationContext context)
    {
        var token = proposed.CancellationToken;
        foreach (var (folder, value) in resources)
        {
            token.ThrowIfCancellationRequested();
            var parsed = folder switch
            {
                "images" => WmlResourceReferenceSyntax.ParseImage(value, cancellationToken: token),
                "sounds" => WmlResourceReferenceSyntax.ParseSound(value, cancellationToken: token),
                "music" => WmlResourceReferenceSyntax.ParseBinaryFilename(value, token),
                _ => null
            };
            if (parsed is not { IsComplete: true, Filenames.Count: > 0 })
                throw new InvalidOperationException($"The new playlist or schedule asset '{value}' has no exact supported filename in {context.DisplayName}.");
        }
    }
}
