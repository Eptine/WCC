using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    private static async Task<WccProjectPreparedReview?> TryReviewPhysicalScenarioRawAsync(
        WccScenarioFieldEditSessionState state, WccProjectSourceEditRequest request, WccCampaignEntryCatalogProjection catalog,
        WccCampaignEntry selected, CancellationToken token, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        if (state.Owner.OpeningOrigin is not { } opening || !WccScenarioFieldRouteAnalyzer.SameSource(opening.Source, state.Source))
            return null;
        var proposed = request.RawPatches[0].ReplacementText;
        var hunks = PackageRawChangedLines(request.Source.Text, proposed);
        if (hunks.Count == 0 || !state.Owner.IsAmended && !InsideScenarioBody(state.Owner, request.Source, hunks, false, null))
            return null;
        var original = Registration(catalog.Capture, selected);
        var baselineOwner = RegisteredOwner(original, opening);
        if (baselineOwner is null)
            throw new InvalidOperationException("The RAW source no longer selects one registered physical scenario in this difficulty.");
        if (!InsideScenarioBody(baselineOwner, request.Source, hunks, false, original.Evaluation)) return null;
        var file = ComposePackageRawHunks(request, hunks);

        var candidate = file.Candidate.CandidateSource;
        var capture = await WccStaticSourceCapture.CaptureAsync(state.Snapshot, state.RootRevisionId,
            state.EntryReview!.CampaignMainSource.Path, [candidate], token, state.ConfiguredAddonsPath).ConfigureAwait(false);
        if (!capture.IsCaptureComplete) throw new InvalidOperationException("The package inputs for the proposed RAW source are incomplete.");
        var after = WccCampaignEntryCatalog.Project(capture, state.Plan, token);
        var change = new WccScenarioFieldSourceChange([file.Candidate]);
        RequireUnchangedSelectedRawTopology(selected, after, change);
        var entry = after.Entries.SingleOrDefault(item => item.Identity == selected.Identity);
        if (entry is null || change.MapRange(opening) is not { } afterOpening)
            throw new InvalidOperationException("The proposed RAW source loses the selected campaign or scenario opening.");
        var context = Registration(capture, entry);
        var owner = RegisteredOwner(context, afterOpening);
        if (owner is null || !InsideScenarioBody(owner, candidate, hunks, true, context.Evaluation))
            throw new InvalidOperationException("The proposed RAW source cannot reopen the same registered physical scenario in this difficulty.");
        diagnostics?.Add(WccSourceSaveCount.ReviewContexts);
        var closure = ClosureIdentity(catalog.Capture);
        var catalogIdentity = SelectedRawCatalogIdentity(catalog, selected);
        return WithWriterInputs(new(new([new(request.Source, candidate, file.Candidate.Patches)]), [file], closure, [ScopeIdentity(state)])
        { PackageRawCatalogIdentity = catalogIdentity, PackageRawReviewIdentity = candidate.ContentHash }, catalog.Capture, token, capture);

        WccCampaignScenarioContext Registration(WccStaticSourceCaptureResult inputs, WccCampaignEntry entry)
        {
            diagnostics?.Add(WccSourceSaveCount.PreprocessingEvaluations);
            using var measure = diagnostics?.Measure(WccSourceSavePhase.Preprocessing);
            return WccCampaignScenarioCatalog.ProjectRawScenarioRegistration(inputs, entry, state.Context, token);
        }
    }

    private static WmlStaticScalarOwner? RegisteredOwner(WccCampaignScenarioContext context, WmlStaticSourceRange opening)
    {
        var matches = context.Projection.Owners.Where(owner => owner is { TagName: "scenario", Parent: null } &&
            SameRange(owner.OpeningOrigin, opening)).Take(2).ToArray();
        if (matches.Length != 1 || WccCampaignCapturedOwner.FindDisplaySpan(matches[0], context.Evaluation, true) is not { } span)
            return null;
        return context.IsComplete || WccCampaignScenarioCatalog.CanInspectUnresolvedScenarioSource(
            new(context.Context, matches[0], context.Evaluation), span) ? matches[0] : null;
    }

    private static bool InsideScenarioBody(WmlStaticScalarOwner owner, WmlStaticSource source,
        IReadOnlyList<PackageRawHunk> hunks, bool candidate, WmlStaticEvaluationResult? evaluation)
    {
        var ranges = WccCampaignScenarioCatalog.PhysicalRawBodyRanges(owner, source, evaluation);
        return hunks.All(hunk =>
        {
            var start = candidate ? hunk.AfterStart : hunk.BeforeStart;
            var length = candidate ? hunk.AfterLength : hunk.BeforeLength;
            return ranges.Any(range => start >= range.Start && start + length <= range.End);
        });
    }
}
