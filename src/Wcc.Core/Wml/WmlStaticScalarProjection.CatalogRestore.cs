using Wcc.Core.Instrumentation;

namespace Wcc.Core.Wml;

public sealed partial class WmlStaticScalarProjection
{
    // The catalog parser already froze all other roots, including new descendants
    // attached by later amendments. For this exact evaluation only, replay the
    // omitted top-level units blocks into one ordinary parser's sibling list.
    internal bool TryRestoreCompleteOwnerInventory(WmlStaticEvaluationResult evaluation,
        CancellationToken token, out WmlStaticScalarProjection? projection)
    {
        projection = null;
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(SourceEvaluation, evaluation) || HasCompleteOwnerInventory || Owners.Count == 0 ||
            _omittedUnitBlocks is not { } blocks || !evaluation.IsComplete || evaluation.OutputLimitExceeded ||
            Diagnostics.Count != 0 || evaluation.Diagnostics.Any(d => d.IsBlocking || d.Origin is null))
            return false;

        using var measurement = WccResolverPerformance.Measure("projection.scalars");
        var units = new Parser(evaluation, token).RunUnitBlocks(blocks.Ranges);
        if (units.Diagnostics.Count != 0 || units.Owners.Count != blocks.OwnerCount) return false;
        var merged = new WmlStaticScalarOwner[Owners.Count + units.Owners.Count];
        var keptIndex = 0;
        var unitIndex = 0;
        var previous = -1;
        for (var i = 0; i < merged.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var useRetainedOwner = keptIndex < Owners.Count && (unitIndex == units.Owners.Count ||
                Owners[keptIndex].ParsedOpeningOffset < units.Owners[unitIndex].ParsedOpeningOffset);
            var owner = useRetainedOwner ? Owners[keptIndex++] : units.Owners[unitIndex++];
            if (!owner.StructureKnown || owner.ParsedOpeningOffset is not { } start || start <= previous ||
                !useRetainedOwner && owner.Parent is null && owner.TagName != "units")
                return false;
            merged[i] = owner;
            previous = start;
        }
        projection = new(Array.AsReadOnly(merged), Diagnostics, evaluation) { _parsedUnitBlocks = blocks.Ranges };
        WccResolverPerformance.Count("projection.catalog-restore-reused-owners", Owners.Count);
        WccResolverPerformance.Count("projection.catalog-restore-parsed-characters",
            blocks.Ranges.Sum(range => (long)range.End - range.Start));
        return true;
    }

    // Menu erasure preserves offsets. Retain the replay coordinates only when
    // the complete unit blocks, including trivia between attributes, survive.
    private OmittedUnitBlocks? UnitBlocksOutside(IReadOnlyList<(int Start, int End)> masks)
    {
        return _omittedUnitBlocks is { } blocks && UnitBlocksDisjoint(blocks.Ranges, masks) ? blocks : null;
    }

    private static bool UnitBlocksDisjoint((int Start, int End)[] blocks, IReadOnlyList<(int Start, int End)> masks)
    {
        var next = 0;
        foreach (var block in blocks)
        {
            while (next < masks.Count && masks[next].End <= block.Start) next++;
            if (next < masks.Count && masks[next].Start < block.End) return false;
        }
        return true;
    }
}
