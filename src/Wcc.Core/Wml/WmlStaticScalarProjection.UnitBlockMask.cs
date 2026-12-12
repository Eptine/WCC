namespace Wcc.Core.Wml;

public sealed partial class WmlStaticScalarProjection
{
    // Physical occurrences in the complete parse, including discontiguous [+units] blocks.
    // Original closing tags on merged owners do not describe these extents.
    private (int Start, int End)[]? _parsedUnitBlocks;

    private bool TryReplayAmendedUnitBlocks(WmlStaticEvaluationResult masked, CancellationToken token,
        out WmlStaticScalarProjection? projection, out int reusedContributions)
    {
        projection = null;
        reusedContributions = 0;
        if (!HasCompleteOwnerInventory || Owners.Count > 262_144 || Diagnostics.Count != 0 ||
            _parsedUnitBlocks is not { Length: > 1 } blocks ||
            SourceEvaluation is not { IsComplete: true, OutputLimitExceeded: false } original ||
            !ReferenceEquals(masked.MaskedOriginalEvaluation, original) || !masked.IsComplete || masked.OutputLimitExceeded ||
            !ReferenceEquals(masked.Diagnostics, original.Diagnostics) || original.Diagnostics.Any(d => d.IsBlocking || d.Origin is null) ||
            original.Text.Length != masked.Text.Length) return false;

        var before = original.Text;
        var after = masked.Text;
        var first = before.AsSpan().CommonPrefixLength(after);
        if (first == before.Length || !blocks.Any(block => first > block.Start && first < block.End)) return false;
        var cursor = 0;
        foreach (var (start, end) in blocks)
        {
            token.ThrowIfCancellationRequested();
            var open = before.AsSpan(start).StartsWith("[+units]", StringComparison.Ordinal) ? "[+units]" : "[units]";
            const string close = "[/units]";
            if (start < cursor || end - start < open.Length + close.Length || end > before.Length ||
                !before.AsSpan(start).StartsWith(open, StringComparison.Ordinal) ||
                !before.AsSpan(end - close.Length, close.Length).SequenceEqual(close) ||
                !before.AsSpan(cursor, start + open.Length - cursor).SequenceEqual(after.AsSpan(cursor, start + open.Length - cursor)) ||
                !TryGetRootMaskBoundaryLine(before, start, open.Length, out _, out _) ||
                !TryGetRootMaskBoundaryLine(before, end - close.Length, close.Length, out _, out _)) return false;
            for (var pos = start + open.Length; pos < end - close.Length; pos++)
            {
                if ((pos & 8191) == 0) token.ThrowIfCancellationRequested();
                if (before[pos] != after[pos] && (after[pos] != ' ' || before[pos] is '\r' or '\n')) return false;
            }
            cursor = end - close.Length;
        }
        if (!before.AsSpan(cursor).SequenceEqual(after.AsSpan(cursor)) ||
            !HasExactMaskSegmentPartition(original, masked, token)) return false;

        // One parser processes every units occurrence in source order. A later amendment may
        // now belong to a different sibling. Require the same physical outer boundaries.
        var parser = new Parser(masked, token);
        var units = parser.RunUnitBlocks(blocks);
        if (units.Diagnostics.Count != 0 || parser.CatalogUnitBlocks is null ||
            !parser.CatalogUnitBlocks.SequenceEqual(blocks) || units.Owners.Any(o => !o.StructureKnown ||
                o.Parent is null && o.TagName != "units")) return false;

        var owners = new List<WmlStaticScalarOwner>(Owners.Count);
        var blockIndex = 0;
        var unitIndex = 0;
        var lastOriginal = -1;
        long contributions = 0;
        foreach (var owner in Owners)
        {
            token.ThrowIfCancellationRequested();
            if (!owner.StructureKnown || owner.ParsedOpeningOffset is not { } opening || opening <= lastOriginal) return false;
            lastOriginal = opening;
            while (blockIndex < blocks.Length && opening >= blocks[blockIndex].End) blockIndex++;
            if (blockIndex < blocks.Length && opening >= blocks[blockIndex].Start) continue;
            while (unitIndex < units.Owners.Count && units.Owners[unitIndex].ParsedOpeningOffset < opening)
                owners.Add(units.Owners[unitIndex++]);
            owners.Add(owner);
            foreach (var field in owner.Fields.Values) contributions += field.Contributions.Count;
        }
        if (contributions > int.MaxValue || owners.Count + units.Owners.Count - unitIndex > 262_144) return false;
        owners.AddRange(units.Owners.Skip(unitIndex));
        projection = new(Array.AsReadOnly(owners.ToArray()), Diagnostics, masked) { _parsedUnitBlocks = blocks };
        reusedContributions = (int)contributions;
        return true;
    }
}
