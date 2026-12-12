using Wcc.Core.Instrumentation;

namespace Wcc.Core.Wml;

public sealed partial class WmlStaticScalarProjection
{
    // Finite construction budgets, not evaluator limits or retained-heap estimates.
    private const int MaximumCatalogViewOwners = 2_097_152;
    private const int MaximumOmittedOwnerRanges = 2_097_152;
    private const int MaximumUnitReplayBlocks = 4096;
    private readonly (int Start, int End)[] _omittedOwnerOutputRanges = [];
    private sealed record OmittedUnitBlocks((int Start, int End)[] Ranges, int OwnerCount);
    private readonly OmittedUnitBlocks? _omittedUnitBlocks;
    private readonly string[] _duplicateRegisteredUnitTypes = [];

    /// <summary>False when this projection deliberately omits whole owner trees.
    /// Evaluation completeness alone cannot establish an omitted namespace or
    /// authorize a whole-output comparison.</summary>
    public bool HasCompleteOwnerInventory { get; } = true;
    // Set only by the unmasked catalog builder after it has retained every
    // binary_path owner. The omitted unit trees cannot contribute a mount.
    internal bool RetainsCatalogBinaryPaths { get; private init; }

    /// <summary>The reached output parsed successfully and every blocking call was confined to a known location.</summary>
    public bool HasOnlyLocalInvocationFailures => SourceEvaluation?.HasOnlyLocalInvocationFailures == true && Diagnostics.Count == 0;

    private WmlStaticScalarProjection(IReadOnlyList<WmlStaticScalarOwner> owners,
        IReadOnlyList<WmlStaticDiagnostic> diagnostics, WmlStaticEvaluationResult evaluation,
        (int Start, int End)[] omittedRanges, OmittedUnitBlocks? blocks, string[] duplicateRegisteredUnitTypes)
        : this(owners, diagnostics, evaluation)
    {
        HasCompleteOwnerInventory = false;
        _omittedOwnerOutputRanges = omittedRanges;
        _omittedUnitBlocks = blocks;
        _duplicateRegisteredUnitTypes = duplicateRegisteredUnitTypes;
    }

    /// <summary>Parses the ordinary structure and diagnostics, retaining field histories for
    /// the scenario catalog and only the required overlap evidence for omitted unit trees.</summary>
    internal static WmlStaticScalarProjection CreateForScenarioCatalog(WmlStaticEvaluationResult evaluation,
        CancellationToken cancellationToken, out IReadOnlyList<WmlStaticSourceRange> registeredUnitOpenings)
    {
        ArgumentNullException.ThrowIfNull(evaluation);
        cancellationToken.ThrowIfCancellationRequested();
        using var measurement = WccResolverPerformance.Measure("projection.scalars");
        var assignments = new List<(int Start, int End)>();
        var parser = new Parser(evaluation, cancellationToken) { CatalogAssignmentRanges = assignments };
        var parsed = parser.Run();
        var assignmentCount = assignments.Count;
        var view = parser.ExceededCatalogRangeBudget ? parsed : parsed.ReduceToScenarioCatalogView(cancellationToken,
            assignments, parser.CatalogUnitBlocks);
        if (view.HasCompleteOwnerInventory && assignmentCount != 0)
        {
            // The shape or range budget requires all roots, including their field histories.
            // Never return the temporary unit skeleton as a complete projection.
            WccResolverPerformance.Count("projection.scenario-catalog-full-fallback");
            parsed = view = new Parser(evaluation, cancellationToken).Run();
        }
        else if (!view.HasCompleteOwnerInventory)
            WccResolverPerformance.Count("projection.scenario-catalog-omitted-contributions", assignmentCount);
        registeredUnitOpenings = Array.AsReadOnly(parsed.Owners.Where(owner => owner.TagName == "unit_type" &&
                owner.Parent is { TagName: "units", Parent: null } && owner.OpeningOrigin is not null)
            .Select(owner => owner.OpeningOrigin!).ToArray());
        return view;
    }

    /// <summary>Retains the exact original non-unit root trees and ordered full
    /// evaluation evidence. It does not retain the original projection or use a
    /// second parser. Unsupported footprints keep the ordinary full projection.</summary>
    internal WmlStaticScalarProjection CreateScenarioCatalogView(CancellationToken cancellationToken = default) =>
        ReduceToScenarioCatalogView(cancellationToken, null, null);

    private WmlStaticScalarProjection ReduceToScenarioCatalogView(CancellationToken cancellationToken,
        List<(int Start, int End)>? recordedAssignments, List<(int Start, int End)>? recordedBlocks)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HasCompleteOwnerInventory || SourceEvaluation is not { } evaluation ||
            Owners.Count > MaximumCatalogViewOwners) return this;
        var omitted = new HashSet<WmlStaticScalarOwner>(ReferenceEqualityComparer.Instance);
        var retained = new HashSet<WmlStaticScalarOwner>(ReferenceEqualityComparer.Instance);
        var owners = new List<WmlStaticScalarOwner>();
        var ranges = recordedAssignments ?? [];
        var registeredTypes = new HashSet<string>(StringComparer.Ordinal);
        var duplicateTypes = new HashSet<string>(StringComparer.Ordinal);
        // Direct compact parsing observes every occurrence, including later
        // amendments. A view derived from full owners has only the original opening
        // and last close, so it can reconstruct blocks for unamended roots only.
        var blocks = recordedAssignments is null ? [] : recordedBlocks;
        foreach (var owner in Owners)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var drop = owner.Parent is null ? owner.TagName == "units" : omitted.Contains(owner.Parent);
            // Ordinary parser order always introduces a parent before its
            // children. Do not infer coverage from a different representation.
            if (owner.Parent is not null && !drop && !retained.Contains(owner.Parent)) return this;
            if (!drop) { retained.Add(owner); owners.Add(owner); continue; }
            if (!omitted.Add(owner) || owner.TagName == "binary_path") return this;
            if (RegisteredUnitTypeId(owner) is { } type && !registeredTypes.Add(type)) duplicateTypes.Add(type);
            if (recordedAssignments is null && blocks is not null && owner.Parent is null)
            {
                if (blocks.Count >= MaximumUnitReplayBlocks || owner.IsAmended ||
                    !TryGetRootMaskRange(evaluation.Text, owner, out _, out _))
                    blocks = null;
                else blocks.Add((owner.ParsedOpeningOffset!.Value,
                    owner.ParsedClosingOffset!.Value + owner.ParsedClosingLength));
            }
            if (owner.OpeningOutputOffset is { } opening &&
                (owner.OpeningOrigin is not { } openingOrigin || !Add(opening, openingOrigin.Length))) return this;
            if (owner.ClosingOutputOffset is { } closing &&
                (owner.ClosingOrigin is not { } closingOrigin || !Add(closing, closingOrigin.Length))) return this;
            if (recordedAssignments is null)
                foreach (var field in owner.Fields.Values)
                foreach (var contribution in field.Contributions)
                    if (!Add(contribution.AssignmentOutputOffset, contribution.AssignmentOutputLength)) return this;
        }
        if (omitted.Count == 0) return this;
        foreach (var owner in Owners)
        foreach (var child in owner.DirectChildren)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(child.Parent, owner) || !omitted.Contains(child) && !retained.Contains(child)) return this;
        }
        ranges.Sort(static (left, right) => left.Start != right.Start
            ? left.Start.CompareTo(right.Start) : right.End.CompareTo(left.End));
        // Remove only duplicates/contained ranges. Do not bridge whitespace,
        // adjacent tokens or overlapping ranges: retaining their exact strict
        // intersection oracle also handles zero-width or reversed query spans.
        var count = 0;
        for (var index = 0; index < ranges.Count; index++)
        {
            if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var range = ranges[index];
            if (count != 0 && range.End <= ranges[count - 1].End) continue;
            ranges[count++] = range;
        }
        var footprint = new (int Start, int End)[count];
        ranges.CopyTo(0, footprint, 0, count);
        cancellationToken.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(owners.ToArray()), Diagnostics, evaluation, footprint,
            blocks is { Count: > 0 } ? new(blocks.ToArray(), omitted.Count) : null, duplicateTypes.ToArray())
            { RetainsCatalogBinaryPaths = evaluation.MaskedOriginalEvaluation is null };

        bool Add(int start, int length)
        {
            if ((ranges.Count & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            // A zero-length input has unusual strict-intersection semantics.
            // The complete ordinary representation remains its exact fallback.
            if (length <= 0 || start < 0 || start > evaluation.Text.Length ||
                length > evaluation.Text.Length - start || ranges.Count == MaximumOmittedOwnerRanges) return false;
            ranges.Add((start, start + length)); return true;
        }
    }

    private static string? RegisteredUnitTypeId(WmlStaticScalarOwner owner) =>
        owner is { TagName: "unit_type", OpeningOutputOffset: not null, ClosingOutputOffset: not null,
            Parent: { TagName: "units", Parent: null, OpeningOutputOffset: not null, ClosingOutputOffset: not null } } &&
        owner.Fields.TryGetValue("id", out var field) && WmlUnitReferenceProjection.Mapped(field) &&
        WmlUnitReferenceProjection.TryLiteral(field.ValueText, out var id) ? id : null;

    internal string? FindDuplicateRegisteredUnitType(IReadOnlySet<string> requestedTypes, CancellationToken token)
    {
        if (requestedTypes.Count == 0) return null;
        if (!HasCompleteOwnerInventory) return _duplicateRegisteredUnitTypes.FirstOrDefault(requestedTypes.Contains);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owner in Owners)
        {
            token.ThrowIfCancellationRequested();
            if (RegisteredUnitTypeId(owner) is { } type && requestedTypes.Contains(type) && !seen.Add(type)) return type;
        }
        return null;
    }

    /// <summary>The same strict intersection predicate as touching any omitted
    /// owner's known tokens, assignment contributions or recursive children.
    /// This is negative footprint evidence, never an authored edit route.</summary>
    internal bool HasOmittedOwnerOutputOverlap(IReadOnlyList<(int Start, int End)> spans)
    {
        ArgumentNullException.ThrowIfNull(spans);
        foreach (var span in spans)
        {
            var low = 0; var high = _omittedOwnerOutputRanges.Length;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (_omittedOwnerOutputRanges[middle].Start < span.End) low = middle + 1;
                else high = middle;
            }
            if (low != 0 && _omittedOwnerOutputRanges[low - 1].End > span.Start) return true;
        }
        return false;
    }
}
