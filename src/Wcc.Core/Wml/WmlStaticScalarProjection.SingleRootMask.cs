namespace Wcc.Core.Wml;

public sealed partial class WmlStaticScalarProjection
{
    private bool TryReplaySingleMaskedRoot(WmlStaticEvaluationResult masked, CancellationToken cancellationToken,
        out WmlStaticScalarProjection? projection, out int reusedContributions)
    {
        projection = null;
        reusedContributions = 0;
        if (!HasCompleteOwnerInventory || Owners.Count > 262_144 || Diagnostics.Count != 0
            || SourceEvaluation is not { IsComplete: true, OutputLimitExceeded: false } original
            || !ReferenceEquals(original, masked.MaskedOriginalEvaluation)
            || !masked.IsComplete || masked.OutputLimitExceeded || original.Text.Length != masked.Text.Length
            || !ReferenceEquals(original.Diagnostics, masked.Diagnostics)
            || original.Diagnostics.Any(item => item.IsBlocking || item.Origin is null)) return false;

        var firstChange = original.Text.AsSpan().CommonPrefixLength(masked.Text);
        if (firstChange == original.Text.Length) return false;
        WmlStaticScalarOwner? target = null;
        var rootCount = 0;
        foreach (var owner in Owners)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (owner.Parent is not null) continue;
            rootCount++;
            // An amended root can have discontiguous source extents. Only an
            // exact, unamended target is eligible; overlapping envelopes of
            // unrelated amended roots have no bearing on the changed owner.
            if (!owner.IsAmended && owner.OpeningOutputOffset is { } start
                && owner.ClosingOutputOffset is { } end && start < firstChange && firstChange < end)
            {
                if (target is not null) return false;
                target = owner;
            }
        }
        if (rootCount < 2 || target is null || !TryGetRootMaskRange(original.Text, target, out _, out _)) return false;
        var opening = target.OpeningOutputOffset!.Value;
        var closing = target.ClosingOutputOffset!.Value;
        var endExclusive = closing + target.ClosingOrigin!.Length;
        if (firstChange < opening + target.OpeningOrigin!.Length ||
            !original.Text.AsSpan(closing).SequenceEqual(masked.Text.AsSpan(closing))) return false;
        for (var index = firstChange; index < closing; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var before = original.Text[index];
            var after = masked.Text[index];
            if (before != after && (after != ' ' || before is '\r' or '\n')) return false;
        }
        if (!HasExactMaskSegmentPartition(original, masked, cancellationToken)) return false;

        // Keep global offsets and run the ordinary parser, including nested
        // amendments, string continuations, conditionals, diagnostics and
        // mapping checks. Reject any parse crossing the original boundary.
        var fresh = new Parser(masked, cancellationToken).Run(opening, endExclusive);
        if (fresh.Diagnostics.Count != 0 || fresh.Owners.Count == 0) return false;
        var replacement = fresh.Owners[0];
        if (replacement.Parent is not null || replacement.IsAmended || replacement.TagName != target.TagName
            || replacement.OpeningOutputOffset != opening || replacement.ClosingOutputOffset != closing
            || fresh.Owners.Skip(1).Any(owner => owner.Parent is null)) return false;

        // Parser order introduces each parent before its children, including
        // descendants added to an earlier, unrelated root by a later amendment.
        // Splice by ancestry instead of assigning those descendants to whichever
        // root happened to be declared most recently.
        var removed = new HashSet<WmlStaticScalarOwner>(ReferenceEqualityComparer.Instance);
        var owners = new List<WmlStaticScalarOwner>(Owners.Count);
        long contributions = 0;
        foreach (var owner in Owners)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReferenceEquals(owner, target))
            {
                removed.Add(owner);
                owners.AddRange(fresh.Owners);
            }
            else if (owner.Parent is { } parent && removed.Contains(parent))
            {
                if (owner.ParsedOpeningOffset is not { } position || position < opening || position >= closing)
                    return false;
                removed.Add(owner);
            }
            else
            {
                if (owner.ParsedOpeningOffset is { } position && position >= opening && position < endExclusive)
                    return false;
                owners.Add(owner);
                foreach (var field in owner.Fields.Values) contributions += field.Contributions.Count;
            }
        }
        if (owners.Count > 262_144 || contributions > int.MaxValue) return false;
        projection = new(Array.AsReadOnly(owners.ToArray()), Diagnostics, masked);
        reusedContributions = (int)contributions;
        return true;
    }
}
