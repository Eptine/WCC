using System.Diagnostics;
using Wcc.Core.Campaigns;
using Wcc.Core.Library;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

/// <summary>Optional read-only preprocessing for one current campaign display.
/// The coordinator owns the checked receipts. Keeping this handle does not retain
/// either the writer's evaluation or the display's campaign and source capture.</summary>
public sealed class WccCommittedGameplayBaselines
{
    private readonly WeakReference<WccProjectSourceEditCoordinator> _owner;
    private readonly WeakReference<WccCampaignEntry> _entry;
    private readonly object _generation;
    private long _attempts, _hits, _fallbacks;
    private long _rebindTicks, _fallbackPreprocessingTicks;
    internal WccCommittedGameplayBaselines(WccProjectSourceEditCoordinator owner, object generation, WccCampaignEntry entry)
    {
        _owner = new(owner);
        _entry = new(entry);
        _generation = generation;
    }
    public long RebindAttempts => Interlocked.Read(ref _attempts);
    public long ReboundContexts => Interlocked.Read(ref _hits);
    public long FallbackContexts => Interlocked.Read(ref _fallbacks);
    public TimeSpan RebindElapsed => TimeSpan.FromTicks(Interlocked.Read(ref _rebindTicks));
    public TimeSpan FallbackPreprocessingElapsed => TimeSpan.FromTicks(Interlocked.Read(ref _fallbackPreprocessingTicks));

    internal void RecordFallbackPreprocessing(long startedTimestamp) =>
        Interlocked.Add(ref _fallbackPreprocessingTicks, Stopwatch.GetElapsedTime(startedTimestamp).Ticks);

    internal WmlStaticEvaluationResult? TryRebind(WccCampaignEntry entry, WmlStaticEvaluationRequest request,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _attempts);
        var started = Stopwatch.GetTimestamp();
        try
        {
            WmlStaticEvaluationResult? result = null;
            if (_entry.TryGetTarget(out var issued) && ReferenceEquals(issued, entry) && _owner.TryGetTarget(out var owner) &&
                ReferenceEquals(request.EntrySource, entry.SourceCapture.EntrySource) &&
                ReferenceEquals(request.IncludeResolver, entry.SourceCapture.IncludeResolver) &&
                entry.Plan!.Contexts.Count(context => context.SemanticKey == request.Context.SemanticKey) == 1)
                result = owner.RebindCommittedGameplay(_generation, request, token);
            if (result is null) Interlocked.Increment(ref _fallbacks);
            else Interlocked.Increment(ref _hits);
            return result;
        }
        finally
        {
            Interlocked.Add(ref _rebindTicks, Stopwatch.GetElapsedTime(started).Ticks);
        }
    }
}

public sealed partial class WccProjectSourceEditCoordinator
{
    private bool _rebindingCommittedGameplay;

    internal WmlStaticEvaluationResult? RebindCommittedUnitRegistry(WccCommittedSourceChangeSet changes,
        WmlStaticEvaluationRequest request, CancellationToken token)
    {
        WccWriterBaselines generation;
        WmlCheckedEvaluation receipt;
        lock (_stateGate)
        {
            if (_committedWriterBaselines is not { UnitRegistryPreview: { } preview } current ||
                !ReferenceEquals(current.CommittedChanges, changes)) return null;
            generation = current;
            receipt = preview;
        }
        var result = receipt.TryRebind(request, token);
        lock (_stateGate) return ReferenceEquals(generation, _committedWriterBaselines) ? result : null;
    }

    /// <summary>Checks the fresh campaign capture and exact successful commit before
    /// offering the existing writer receipts to an ordinary gameplay display request.</summary>
    public WccCommittedGameplayBaselines? GetCommittedGameplayBaselines(WccCommittedSourceChangeSet committedChanges,
        string projectIdentity, string projectRoot, string? profileIdentity, string? configuredAddonsPath,
        WccLibrarySnapshot snapshot, WccPackageRevisionId rootRevision, WccCampaignEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(projectRoot) || !Path.IsPathFullyQualified(projectRoot) ||
            configuredAddonsPath is not null && !Path.IsPathFullyQualified(configuredAddonsPath)) return null;
        var root = NormalizeOptionalDirectory(projectRoot)!;
        (string SourceFingerprint, bool IncludesUnitData) scope;
        string? reviewedEntry;
        object marker;
        lock (_stateGate)
        {
            if (_committedWriterBaselines is not { Scope: { } expected } current ||
                !ReferenceEquals(current.CommittedChanges, committedChanges) || current.DisplayEntryIdentity != entry.Identity ||
                !current.BelongsTo(projectIdentity, root, profileIdentity)) return null;
            scope = expected;
            reviewedEntry = current.ReviewedEntryIdentity;
            marker = current.TicketMarker;
        }
        var capture = entry.SourceCapture;
        if (!entry.IsContextComplete || entry.Plan is not { } plan || !capture.IsCaptureComplete ||
            capture.CaptureSnapshot is not { } snapshotReference || !snapshotReference.TryGetTarget(out var capturedSnapshot) ||
            !ReferenceEquals(snapshot, capturedSnapshot) ||
            capture.CaptureRootRevision != rootRevision || !snapshot.RevisionsById.TryGetValue(rootRevision, out var revision) ||
            !snapshot.PackagesById.TryGetValue(revision.PackageId, out var package) ||
            !package.IsAvailable || package.StorageMode != WccPackageStorageMode.WorkingCopy ||
            package.SourceKind != WccPackageSourceKinds.WccProject || !SameOptionalDirectory(root, package.SourceLocation) ||
            !SameOptionalDirectory(configuredAddonsPath, capture.CaptureAddonsPath) ||
            capture.EntrySource!.Path != plan.CampaignMainSourcePath || capture.EntrySource.ContentHash != plan.CampaignMainTextHash)
            return null;
        var actual = WccScenarioFieldStaticReviewer.WriterBaselineScope(projectIdentity, root, profileIdentity,
            NormalizeOptionalDirectory(configuredAddonsPath), snapshot, rootRevision, reviewedEntry, plan,
            capture, null, capture.CaptureIncludesUnitData, cancellationToken);
        // Unit edits additionally capture a Core unit-data prelude for reference checks.
        // The ordinary gameplay receipt has its own exact prelude and include checks at rebind.
        if (actual.SourceFingerprint != scope.SourceFingerprint || actual.IncludesUnitData && !scope.IncludesUnitData)
            return null;
        lock (_stateGate)
            return ReferenceEquals(_committedWriterBaselines?.TicketMarker, marker) ? new(this, marker, entry) : null;
    }

    internal WmlStaticEvaluationResult? RebindCommittedGameplay(object generation, WmlStaticEvaluationRequest request,
        CancellationToken token)
    {
        WmlCheckedEvaluation receipt;
        lock (_stateGate)
        {
            if (_rebindingCommittedGameplay || _committedWriterBaselines is not { } current ||
                !ReferenceEquals(current.TicketMarker, generation) || current.Peek(request.Context.SemanticKey) is not { } found)
                return null;
            receipt = found;
            _rebindingCommittedGameplay = true;
        }
        try
        {
            // Resolve and remap into the new request without holding the coordinator
            // gate or consuming the receipt reserved for the next checked Prepare.
            var result = receipt.TryRebind(request, token);
            token.ThrowIfCancellationRequested();
            lock (_stateGate)
                return ReferenceEquals(_committedWriterBaselines?.TicketMarker, generation) ? result : null;
        }
        finally
        {
            lock (_stateGate) _rebindingCommittedGameplay = false;
        }
    }
}
