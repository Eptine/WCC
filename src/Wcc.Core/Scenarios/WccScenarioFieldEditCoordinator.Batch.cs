using Wcc.Core.Projects;

namespace Wcc.Core.Scenarios;

public sealed record WccScenarioFieldBatchEditResult(
    WccScenarioFieldEditStatus Status,
    string Diagnostic,
    WccScenarioFieldBatchEditTicket? Ticket = null,
    WccScenarioFieldBatchCandidate? Candidate = null,
    WccScenarioFieldBatchReviewResult? Review = null,
    WccTextAtomicReplaceResult? Save = null)
{
    public WccCommittedSourceChangeSet? CommittedChanges { get; internal init; }
    public bool IsPrepared => Status == WccScenarioFieldEditStatus.Prepared;
    public bool IsSuccess => Status is WccScenarioFieldEditStatus.Succeeded
        or WccScenarioFieldEditStatus.SucceededWithCleanupWarning;
    public bool AuthorizesPersistence => false;
}

/// <summary>Opaque authority for exactly one attempted collected source write.</summary>
public sealed class WccScenarioFieldBatchEditTicket
{
    internal WccScenarioFieldBatchEditTicket(WccProjectSourceEditTicket projectTicket, WccScenarioFieldBatchReviewResult review,
        WccScenarioFieldReviewScope scope)
    {
        ProjectTicket = projectTicket;
        Review = review;
        Scope = scope;
    }

    public bool IsConsumed => ProjectTicket.IsConsumed;
    internal WccProjectSourceEditTicket ProjectTicket { get; }
    internal WccScenarioFieldBatchReviewResult Review { get; }
    internal WccScenarioFieldReviewScope Scope { get; }
}

public sealed partial class WccScenarioFieldEditCoordinator
{
    public ValueTask<WccScenarioFieldBatchEditResult> PrepareBatchAsync(IEnumerable<WccScenarioFieldEditProposal> proposals,
        CancellationToken cancellationToken = default) =>
        PrepareFieldsAsync(proposals, single: false, cancellationToken);

    private async ValueTask<WccScenarioFieldBatchEditResult> PrepareFieldsAsync(IEnumerable<WccScenarioFieldEditProposal> proposals,
        bool single, CancellationToken cancellationToken)
    {
        var prepared = await _projectWriter.PrepareCompatibilityFieldsAsync(proposals, single, cancellationToken).ConfigureAwait(false);
        var file = prepared.Candidate?.Files.SingleOrDefault();
        var scope = file?.FieldReviewScope ?? WccScenarioFieldReviewScope.Scenario;
        var result = prepared.AsCompatibilityFieldBatchResult(file?.Source, scope);
        if (result.Status == WccScenarioFieldEditStatus.RecoveryRequired) return result with { Save = Recovery };
        if (!prepared.IsPrepared) return result;
        if (prepared.Ticket is null || result.Candidate is null || result.Review is not { IsReadyForReview: true } review
            || single && (result.Candidate.Edits.Count != 1 || review.Fields.Count != 1))
            return new(WccScenarioFieldEditStatus.ReviewChanged, "The submitted field has no complete project review.");
        return result with { Ticket = new(prepared.Ticket, review, scope) };
    }

    public async ValueTask<WccScenarioFieldBatchEditResult> CommitBatchAsync(WccScenarioFieldBatchEditTicket ticket,
        CancellationToken cancellationToken = default)
    {
        var saved = await _projectWriter.CommitAsync(ticket?.ProjectTicket!, cancellationToken).ConfigureAwait(false);
        var result = saved.AsCompatibilityFieldBatchResult(ticket?.Review.Candidate?.Source,
            ticket?.Scope ?? WccScenarioFieldReviewScope.Scenario);
        // A spent or foreign ticket cannot supply the caller's diagnostics. A write reports its original reviewed proposal.
        if (ticket is not null && (saved.Candidate is not null || saved.Status == WccProjectSourceEditStatus.ReviewChanged))
            return result with { Candidate = ticket.Review.Candidate, Review = ticket.Review };
        return result;
    }
}
