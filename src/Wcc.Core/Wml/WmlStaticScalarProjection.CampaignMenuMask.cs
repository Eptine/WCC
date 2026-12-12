namespace Wcc.Core.Wml;

public sealed partial class WmlStaticScalarProjection
{
    // A selected chapter erases entire root [campaign] declarations. A later
    // [+campaign] could change target, so *all* campaign roots must have exact,
    // unamended bounds. Amendments of other tags still reach their old parents.
    internal bool TryCreateCampaignMenuView(WmlStaticEvaluationResult masked,
        IReadOnlyList<(int Start, int End)> ranges, CancellationToken cancellationToken,
        out WmlStaticScalarProjection? projection, out int reusedContributions)
    {
        projection = null;
        reusedContributions = 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (ranges.Count is 0 or > 4096 || Owners.Count > MaximumCatalogViewOwners
            || SourceEvaluation is not { IsComplete: true, OutputLimitExceeded: false, MaskedOriginalEvaluation: null } source
            || !ReferenceEquals(source, masked.MaskedOriginalEvaluation)
            || !masked.IsComplete || masked.OutputLimitExceeded || Diagnostics.Count != 0
            || !ReferenceEquals(source.Diagnostics, masked.Diagnostics)
            || source.Diagnostics.Any(item => item.IsBlocking || item.Origin is null)
            || source.Text.Length != masked.Text.Length || HasOmittedOwnerOutputOverlap(ranges)) return false;

        var cursor = 0;
        foreach (var (start, end) in ranges)
        {
            if (start < cursor || end <= start || end > source.Text.Length
                || !source.Text.AsSpan(cursor, start - cursor).SequenceEqual(masked.Text.AsSpan(cursor, start - cursor)))
                return false;
            for (var index = start; index < end; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var expected = source.Text[index] is '\r' or '\n' ? source.Text[index] : ' ';
                if (masked.Text[index] != expected) return false;
            }
            cursor = end;
        }
        if (!source.Text.AsSpan(cursor).SequenceEqual(masked.Text.AsSpan(cursor))
            || !HasExactMaskSegmentPartition(source, masked, cancellationToken)) return false;

        var removed = new HashSet<WmlStaticScalarOwner>(ReferenceEqualityComparer.Instance);
        var retained = new List<WmlStaticScalarOwner>(Owners.Count);
        var nextRange = 0;
        var previousMenuEnd = 0;
        long contributions = 0;
        foreach (var owner in Owners)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Parser order introduces a parent before any child. Descendants
            // added by unrelated later amendments need not be contiguous.
            if (owner.Parent is { } parent && removed.Contains(parent))
            {
                removed.Add(owner);
                continue;
            }
            if (owner.Parent is null && owner.TagName == "campaign")
            {
                if (owner.IsAmended || !owner.StructureKnown
                    || !TryGetRootMaskRange(source.Text, owner, out var start, out var end)
                    || start < previousMenuEnd) return false;
                previousMenuEnd = end;
                if (nextRange < ranges.Count && ranges[nextRange] == (start, end))
                {
                    nextRange++;
                    removed.Add(owner);
                    continue;
                }
            }
            retained.Add(owner);
            foreach (var field in owner.Fields.Values) contributions += field.Contributions.Count;
        }
        if (nextRange != ranges.Count || contributions > int.MaxValue) return false;
        // The compact planning view omitted only [units] trees. Its exact token
        // footprint is disjoint from the erased ranges and offsets are unchanged.
        var owners = Array.AsReadOnly(retained.ToArray());
        projection = HasCompleteOwnerInventory ? new(owners, Diagnostics, masked)
            { _parsedUnitBlocks = _parsedUnitBlocks is { } blocks && UnitBlocksDisjoint(blocks, ranges) ? blocks : null }
            : new(owners, Diagnostics, masked, _omittedOwnerOutputRanges, UnitBlocksOutside(ranges), _duplicateRegisteredUnitTypes);
        reusedContributions = (int)contributions;
        return true;
    }
}
