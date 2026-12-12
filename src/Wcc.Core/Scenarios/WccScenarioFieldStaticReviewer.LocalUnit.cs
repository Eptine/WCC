using Wcc.Core.Units;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    internal static bool IsLoadedUnitOnly(IReadOnlyList<WccProjectSourceEditRequest> requests) =>
        requests.Count == 1 && requests[0] is { UnitTypeUpdate.LoadedSnapshot: not null, Fields.Count: 0,
            RawPatches.Count: 0, InitialSettings: null, CampaignStructure: null, CampaignCredits: null,
            DifficultyFields.Count: 0, SideTopology: null, LeaderAdditions.Count: 0, PresetStorage: null,
            PackageEdit: null, ScenarioCreation: null, UnitTypeCreation: null, StoryEdit: null, UnitInstances.Count: 0 };

    private static WccProjectPreparedReview ReviewLoadedUnit(IReadOnlyList<WccScenarioFieldEditSessionState> states,
        WccProjectSourceEditRequest request, CancellationToken cancellationToken, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = states.Single();
        var edit = request.UnitTypeUpdate!;
        if (CheckScope(state) is { } problem) throw new InvalidOperationException(problem);
        if (state.ReviewScope != WccScenarioFieldReviewScope.CampaignMenu || !state.IsWritable ||
            edit.ProjectCapture.CaptureRootRevision != state.RootRevisionId ||
            !PathComparer.Equals(state.ProjectRootPath, edit.ProjectRootPath) ||
            !Contains(state.ProjectRootPath, edit.OriginalSource.Path) ||
            edit.ProjectCapture.EntrySource is not { } main ||
            !WccUnitTypeUpdatePlanner.SameSource(main, state.EntryReview?.CampaignMainSource ?? state.Source) ||
            !WccUnitTypeUpdatePlanner.SameSource(request.Source, state.Source))
            throw new InvalidOperationException("The edited unit is not bound to this open writable campaign.");
        WccUnitTypeUpdatePlanner.ValidateSourceEvidence(state.Snapshot, edit, state.RootRevisionId);
        if (edit.ReferenceScopeContexts.Count > 0 && (state.Plan is null ||
            !edit.ReferenceScopeContexts.SequenceEqual(state.Plan.Contexts.Select(context => context.SemanticKey))))
            throw new InvalidOperationException("The unit's checked reference scopes no longer match the campaign difficulties.");
        var patch = new WccScenarioFieldSourcePatch(edit.OriginalRange.StartOffset, edit.OriginalRange.Length, edit.CandidateRange.Text);
        var file = new WccProjectSourceFileCandidate(edit.OriginalSource, edit.CandidateSource, [patch]);
        diagnostics?.Add(WccSourceSaveCount.ComposedFiles);
        diagnostics?.Add(WccSourceSaveCount.SourcePatches);
        diagnostics?.Add(WccSourceSaveCount.LocalSourceReviews);
        diagnostics?.Add(WccSourceSaveCount.UnitReferenceScopeContexts, edit.ReferenceScopeContexts.Count);
        // The coordinator guards the exact disk revision through staging and
        // commit. This proposal has no other writes or imported resources.
        var closure = edit.RequiresCoreUnitClosure ? UnitTypeCreationClosureIdentity(edit.ProjectCapture, diagnostics) : edit.Identity;
        return new(new([file]), [], closure, [ScopeIdentity(state)])
            { UsesLoadedSource = true, IncludesCoreUnitData = edit.RequiresCoreUnitClosure };
    }
}
