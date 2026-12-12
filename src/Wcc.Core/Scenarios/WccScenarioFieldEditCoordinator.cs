using Wcc.Core.Library;
using Wcc.Core.Projects;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>
/// One source-backed WCC publication. Hosts invalidate before changing source,
/// selection, context, index, project access or profile. No display value grants
/// write authority; this coordinator owns the separate review/save lifetime.
/// </summary>
public enum WccScenarioFieldReviewScope { Scenario, CampaignMenu }

public sealed record WccScenarioFieldEditSessionState(
    string ProjectIdentity,
    string ProjectRootPath,
    string ProjectRevision,
    bool IsWritable,
    WccLibrarySnapshot Snapshot,
    WccPackageRevisionId RootRevisionId,
    WmlStaticSource Source,
    WmlCampaignEvaluationPlan? Plan,
    WmlEvaluationContext Context,
    WmlStaticScalarOwner Owner,
    string? ConfiguredAddonsPath = null,
    string? ProfileIdentity = null)
{
    public WccScenarioFieldReviewScope ReviewScope { get; init; }
    public WccCampaignEntryReviewIntent? EntryReview { get; init; }
}

public enum WccScenarioFieldEditStatus
{
    Prepared, Succeeded, SucceededWithCleanupWarning, InvalidRequest,
    SessionUnavailable, ReadOnly, StaleSession, DiskRevisionRefused,
    ReviewRefused, ReviewChanged, InvalidTicket, TicketAlreadyConsumed,
    FileInUse, SaveRefused, RecoveryRequired
}

public sealed record WccScenarioFieldEditResult(
    WccScenarioFieldEditStatus Status,
    string Diagnostic,
    WccScenarioFieldEditTicket? Ticket = null,
    WccScenarioFieldCandidate? Candidate = null,
    WccScenarioFieldReviewResult? Review = null,
    WccTextAtomicReplaceResult? Save = null)
{
    public WccCommittedSourceChangeSet? CommittedChanges { get; internal init; }
    public bool IsPrepared => Status == WccScenarioFieldEditStatus.Prepared;
    public bool IsSuccess => Status is WccScenarioFieldEditStatus.Succeeded
        or WccScenarioFieldEditStatus.SucceededWithCleanupWarning;
    public bool AuthorizesPersistence => false;
}

/// <summary>Opaque coordinator-owned authority for exactly one attempted save.</summary>
public sealed class WccScenarioFieldEditTicket
{
    internal WccScenarioFieldEditTicket(WccScenarioFieldBatchEditTicket batchTicket, WccScenarioFieldReviewResult review)
    {
        BatchTicket = batchTicket;
        Review = review;
    }

    public bool IsConsumed => BatchTicket.IsConsumed;
    internal WccScenarioFieldBatchEditTicket BatchTicket { get; }
    internal WccScenarioFieldReviewResult Review { get; }
}

/// <summary>Single-file scalar proposals share the project writer's review, single-attempt ticket and recovery.</summary>
public sealed partial class WccScenarioFieldEditCoordinator
{
    private readonly WccProjectSourceEditCoordinator _projectWriter;

    public WccScenarioFieldEditCoordinator() : this(collectDiagnostics: false) { }
    public WccScenarioFieldEditCoordinator(bool collectDiagnostics)
        : this(new WccProjectSourceEditCoordinator(collectDiagnostics, verifyLiveScenarioInputs: true)) { }

    // Fault-injection fixtures use the same project writer boundary as other project saves.
    private WccScenarioFieldEditCoordinator(WccProjectSourceEditCoordinator projectWriter) => _projectWriter = projectWriter;

    public WccSourceSaveDiagnostics? LastDiagnostics => _projectWriter.LastDiagnostics;
    public WccProjectSourceEditResult? ProjectRecovery => _projectWriter.Recovery;
    public WccTextAtomicReplaceResult? Recovery => ProjectRecovery?.Files.FirstOrDefault()?.Save;

    public void SetSession(WccScenarioFieldEditSessionState state)
    {
        if (state is null)
        {
            _projectWriter.InvalidateSession();
            throw new ArgumentNullException(nameof(state));
        }
        _projectWriter.SetSession([state]);
    }

    public void InvalidateSession() => _projectWriter.InvalidateSession();

    public async ValueTask<WccScenarioFieldEditResult> PrepareAsync(WccScenarioFieldRoute route,
        WmlFieldOperation operation, string? requestedValue, CancellationToken cancellationToken = default)
    {
        var result = await PrepareFieldsAsync([new(route, operation, requestedValue)], single: true, cancellationToken)
            .ConfigureAwait(false);
        var batch = result.Review;
        if (batch is null) return new(result.Status, result.Diagnostic, Save: result.Save);
        var candidate = result.Candidate?.Edits.SingleOrDefault();
        var field = batch.Fields.SingleOrDefault();
        var contexts = field?.Contexts.Select(row => row with
        {
            CoupledEffects = batch.Contexts.FirstOrDefault(context => context.ContextSemanticKey == row.ContextSemanticKey)?.CoupledEffects
                ?? row.CoupledEffects
        });
        var review = new WccScenarioFieldReviewResult(batch.IsReadyForReview, batch.Diagnostic, candidate, batch.ReviewIdentity, contexts);
        var ticket = result.Ticket is null ? null : new WccScenarioFieldEditTicket(result.Ticket, review);
        return new(result.Status, result.Diagnostic, ticket, candidate, review, result.Save);
    }

    public async ValueTask<WccScenarioFieldEditResult> CommitAsync(WccScenarioFieldEditTicket ticket,
        CancellationToken cancellationToken = default)
    {
        var result = await CommitBatchAsync(ticket?.BatchTicket!, cancellationToken).ConfigureAwait(false);
        var review = result.Review is null ? null : ticket?.Review;
        return new(result.Status, result.Diagnostic, Candidate: review?.Candidate, Review: review, Save: result.Save)
            { CommittedChanges = result.CommittedChanges };
    }
}
