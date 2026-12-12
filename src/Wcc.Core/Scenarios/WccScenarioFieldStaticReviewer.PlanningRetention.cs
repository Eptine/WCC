using System.Runtime.CompilerServices;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PairedEvaluation EvaluateProjectPlanningBaseline(WccStaticSourceCaptureResult capture,
        WmlEvaluationContext context, WmlCampaignEvaluationPlan? plan, WmlStaticSingleplayerEnvironment environment,
        bool retainFullInventory, CancellationToken cancellationToken, WccSourceSaveDiagnosticCollector? diagnostics,
        WmlCheckedEvaluation? checkedBaseline, WmlStaticEvaluator.IncludePrefix? prefix)
    {
        return EvaluateWriterRequest(capture, context, plan, environment, null, cancellationToken, diagnostics,
            null, null, checkedBaseline, compactPlanningView: !retainFullInventory, prefix: prefix);
    }

    // Keep this at the original scoping phase, after every baseline completeness
    // check. A proved campaign-root erasure keeps the compact unit footprint.
    // Otherwise parse the same masked evaluation and compact it before the next context.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PairedEvaluation ScopeProjectPlanningMenu(PairedEvaluation planning,
        WmlStaticScalarOwner selected, bool retainFullInventory, CancellationToken cancellationToken)
    {
        RequireProjectPlanningEvaluationIdentity(planning);
        var scoped = ScopeSelectedCampaignMenu(planning, selected, null);
        return CompactProjectPlanningEvaluation(scoped, retainFullInventory, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PairedEvaluation CompactProjectPlanningEvaluation(PairedEvaluation full,
        bool retainFullInventory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireProjectPlanningEvaluationIdentity(full);
        if (retainFullInventory) return full;
        var view = full.Projection.CreateScenarioCatalogView(cancellationToken);
        if (ReferenceEquals(view, full.Projection)) return full;
        // Do not record-clone a pair's evaluation-specific caches or retain the
        // original projection through an adapter/closure.
        return new(full.Evaluation, view)
        { CancellationToken = full.CancellationToken, Diagnostics = full.Diagnostics, SelectedMenuRanges = full.SelectedMenuRanges };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PairedEvaluation RestoreProjectReviewEvaluation(PairedEvaluation planning,
        CancellationToken cancellationToken, WccSourceSaveDiagnosticCollector? diagnostics)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireProjectPlanningEvaluationIdentity(planning);
        if (planning.Projection.HasCompleteOwnerInventory) return planning;
        diagnostics?.Add(WccSourceSaveCount.ScalarProjections);
        WmlStaticScalarProjection projection;
        using (diagnostics?.Measure(WccSourceSavePhase.ScalarProjection))
        using (diagnostics?.Measure(WccSourceSavePhase.RestorePlanningProjection))
        {
            if (planning.Projection.TryRestoreCompleteOwnerInventory(planning.Evaluation, cancellationToken, out var restored))
            {
                projection = restored!;
                diagnostics?.Add(WccSourceSaveCount.RestoredPlanningViews);
                diagnostics?.Add(WccSourceSaveCount.ReusedPlanningOwners, planning.Projection.Owners.Count);
            }
            else projection = WmlStaticScalarProjection.Create(planning.Evaluation, cancellationToken);
        }
        diagnostics?.ObserveProjection(projection);
        return new(planning.Evaluation, projection)
        { CancellationToken = planning.CancellationToken, Diagnostics = diagnostics ?? planning.Diagnostics,
            SelectedMenuRanges = planning.SelectedMenuRanges };
    }

    private static void RequireProjectPlanningEvaluationIdentity(PairedEvaluation pair)
    {
        if (!ReferenceEquals(pair.Projection.SourceEvaluation, pair.Evaluation))
            throw new InvalidOperationException("The project planning projection does not belong to its paired evaluation.");
    }

    private static bool NeedsFullProjectPlanningInventory(IReadOnlyList<WccScenarioFieldEditSessionState> states,
        IReadOnlyList<WccProjectSourceEditRequest> requests)
    {
        // This early ownership veto observes macro openings anywhere in MENU.
        // Keep its complete original forest until an equivalent detached proof
        // is established; invocation traces alone are not substituted for it.
        if (requests.Any(request => request.StoryEdit is { } story &&
                (story.DefinitionCandidate is not null || story.Snapshot.DefinitionBinding is not null))) return true;
        var requested = states.Select(state => state.Owner)
            .Concat(requests.SelectMany(request => request.Fields).Select(proposal => proposal.Route.Owner))
            .Concat(requests.SelectMany(request => request.DifficultyFields).Select(edit => edit.Snapshot.Owner))
            .Concat(requests.SelectMany(request => request.InitialSettings?.SideFlags ?? []).Select(flag => flag.SideOwner))
            .Concat(requests.Where(request => request.SideTopology is not null).Select(request => request.SideTopology!.Snapshot.Owner))
            .Concat(requests.SelectMany(request => request.LeaderAdditions).Select(edit => edit.Snapshot.SideOwner))
            .Concat(requests.SelectMany(request => request.UnitInstances).Select(edit => edit.Snapshot.SideOwner));
        return requested.Any(IsGlobalUnitPlanningOwner);
    }

    private static bool IsGlobalUnitPlanningOwner(WmlStaticScalarOwner owner)
    {
        var depth = 0;
        while (owner.Parent is { } parent)
        {
            if (++depth > 1024) return true; // Unknown/cyclic ancestry keeps the full fallback.
            owner = parent;
        }
        return owner.TagName == "units";
    }
}
