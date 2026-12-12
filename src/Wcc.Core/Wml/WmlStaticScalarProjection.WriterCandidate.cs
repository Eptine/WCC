namespace Wcc.Core.Wml;

public sealed partial class WmlStaticScalarProjection
{
    // Both inputs are completed writer evaluations in this Prepare. Reuse only
    // immutable scalar evidence whose exact coordinates, source objects and
    // expansion provenance the freshly preprocessed candidate reproduces.
    internal bool TryProjectWriterCandidate(WmlStaticEvaluationResult candidate,
        IReadOnlyList<(int Start, int End)>? selectedMenuRanges, CancellationToken token,
        out WmlStaticScalarProjection? projection, out bool replayedRoot)
    {
        projection = null;
        replayedRoot = false;
        token.ThrowIfCancellationRequested();
        if (!HasCompleteOwnerInventory || Owners.Count is 0 or > 262_144 || Diagnostics.Count != 0
            || SourceEvaluation is not { IsComplete: true, OutputLimitExceeded: false } scoped
            || candidate is not { IsComplete: true, OutputLimitExceeded: false, MaskedOriginalEvaluation: null }
            || (scoped.MaskedOriginalEvaluation is null) != (selectedMenuRanges is null)) return false;
        var before = scoped.MaskedOriginalEvaluation ?? scoped;
        // The scalar parser checks for unlocated diagnostics. Mapped nonblocking
        // warnings stay on the candidate's own evaluation and invocation evidence.
        if (before.Diagnostics.Any(d => d.IsBlocking || d.Origin is null) ||
            candidate.Diagnostics.Any(d => d.IsBlocking || d.Origin is null) || before.SourceInputs is null ||
            candidate.SourceInputs is null || !ReferenceEquals(before.SourceContext, candidate.SourceContext)) return false;
        var oldSegments = before.Segments;
        var newSegments = candidate.Segments;
        var stacks = new HashSet<(IReadOnlyList<WmlStaticExpansionFrame>, IReadOnlyList<WmlStaticExpansionFrame>)>();
        var head = 0;
        var start = 0;
        while (head < oldSegments.Count && head < newSegments.Count)
        {
            token.ThrowIfCancellationRequested();
            var first = oldSegments[head];
            if (first.OutputOffset != start || first.Text.Length > before.Text.Length - start ||
                !SameSegment(first, newSegments[head])) break;
            start += first.Text.Length;
            head++;
        }
        if (before.Text.Length != candidate.Text.Length)
            return TryProjectWriterSuffix(scoped, candidate, selectedMenuRanges, start, token, out projection);
        if (start == before.Text.Length && head == oldSegments.Count && head == newSegments.Count)
        {
            if (!before.Text.AsSpan().SequenceEqual(candidate.Text)) return false;
            var unchanged = selectedMenuRanges is null ? candidate : candidate.WithSelectedEntryMenuMask(scoped.Text);
            projection = new(Owners, Diagnostics, unchanged) { _parsedUnitBlocks = _parsedUnitBlocks };
            return true;
        }
        var oldTail = oldSegments.Count;
        var newTail = newSegments.Count;
        var end = before.Text.Length;
        while (oldTail > head && newTail > head)
        {
            token.ThrowIfCancellationRequested();
            var last = oldSegments[oldTail - 1];
            if (last.OutputOffset != end - last.Text.Length || !SameSegment(last, newSegments[newTail - 1])) break;
            end = last.OutputOffset;
            oldTail--;
            newTail--;
        }
        if (start >= end || !before.Text.AsSpan(0, start).SequenceEqual(candidate.Text.AsSpan(0, start)) ||
            !before.Text.AsSpan(end).SequenceEqual(candidate.Text.AsSpan(end))) return false;
        WmlStaticScalarOwner? target = null;
        foreach (var owner in Owners)
        {
            token.ThrowIfCancellationRequested();
            if (owner.Parent is not null || owner.IsAmended || owner.OpeningOutputOffset is not { } opening ||
                owner.ClosingOutputOffset is not { } closing || closing <= start || opening >= end) continue;
            if (target is not null) return false;
            target = owner;
        }
        if (target is null || selectedMenuRanges is not null && target.TagName == "campaign" ||
            !TryGetRootMaskRange(before.Text, target, out _, out _)) return false;
        var open = target.OpeningOutputOffset!.Value;
        var close = target.ClosingOutputOffset!.Value;
        var afterClose = close + target.ClosingOrigin!.Length;
        var replayStart = Math.Min(start, open);
        var replayEnd = Math.Max(end, afterClose);
        if (selectedMenuRanges?.Any(range => range.Start < replayEnd && range.End > replayStart) == true ||
            !before.Text.AsSpan(replayStart, open - replayStart).SequenceEqual(candidate.Text.AsSpan(replayStart, open - replayStart)) ||
            !before.Text.AsSpan(afterClose, replayEnd - afterClose).SequenceEqual(candidate.Text.AsSpan(afterClose, replayEnd - afterClose)) ||
            !IsWriterRootTrivia(before.Text, replayStart, open, token) || !IsWriterRootTrivia(before.Text, afterClose, replayEnd, token) ||
            !SameRootMaskTag(before.Text, candidate.Text, open, target.OpeningOrigin!.Length) ||
            !SameRootMaskTag(before.Text, candidate.Text, close, target.ClosingOrigin.Length) ||
            !TryGetRootMaskBoundaryLine(candidate.Text, open, target.OpeningOrigin.Length, out _, out _) ||
            !TryGetRootMaskBoundaryLine(candidate.Text, close, target.ClosingOrigin.Length, out _, out _)) return false;
        var scopedCandidate = candidate;
        if (selectedMenuRanges is not null)
        {
            // The original selected-entry proof erased only these other campaign
            // roots. Their raw text, mappings, coordinates and ancestry all survive.
            var text = string.Concat(scoped.Text.AsSpan(0, open), candidate.Text.AsSpan(open, afterClose - open),
                scoped.Text.AsSpan(afterClose));
            scopedCandidate = candidate.WithSelectedEntryMenuMask(text);
        }
        var fresh = new Parser(scopedCandidate, token).Run(open, afterClose);
        if (fresh.Diagnostics.Count != 0 || fresh.Owners.Count == 0) return false;
        var replacement = fresh.Owners[0];
        if (replacement.Parent is not null || replacement.IsAmended || replacement.TagName != target.TagName ||
            replacement.OpeningOutputOffset != open || replacement.ClosingOutputOffset != close ||
            fresh.Owners.Skip(1).Any(owner => owner.Parent is null)) return false;
        var removed = new HashSet<WmlStaticScalarOwner>(ReferenceEqualityComparer.Instance);
        var owners = new List<WmlStaticScalarOwner>(Owners.Count);
        foreach (var owner in Owners)
        {
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(owner, target))
            {
                removed.Add(owner);
                owners.AddRange(fresh.Owners);
            }
            else if (owner.Parent is { } parent && removed.Contains(parent))
            {
                if (owner.ParsedOpeningOffset is not { } pos || pos < open || pos >= close) return false;
                removed.Add(owner);
            }
            else
            {
                if (owner.ParsedOpeningOffset is not { } pos || pos >= replayStart && pos < replayEnd) return false;
                owners.Add(owner);
            }
        }
        if (owners.Count > 262_144) return false;
        projection = new(Array.AsReadOnly(owners.ToArray()), Diagnostics, scopedCandidate);
        replayedRoot = true;
        return true;

        bool SameSegment(WmlStaticOutputSegment a, WmlStaticOutputSegment b)
        {
            if (a.OutputOffset != b.OutputOffset || a.Text.Length == 0 || a.Text != b.Text || a.Origin != b.Origin ||
                a.Origin.Length != a.Text.Length) return false;
            var left = a.ExpansionStack;
            var right = b.ExpansionStack;
            if (ReferenceEquals(left, right)) return true;
            if (left.Count != right.Count) return false;
            if (left.Count == 0 || stacks.Contains((left, right))) return true;
            for (var i = 0; i < left.Count; i++)
            {
                var old = left[i];
                var current = right[i];
                if (old.MacroName != current.MacroName || old.Definition != current.Definition ||
                    !old.InvocationOrigins.SequenceEqual(current.InvocationOrigins) ||
                    !SameParameters(old.RequiredParameters, current.RequiredParameters) ||
                    !SameParameters(old.OptionalParameters, current.OptionalParameters)) return false;
            }
            if (stacks.Count < 131_072) stacks.Add((left, right));
            return true;
        }
        static bool SameParameters(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
            left is null || right is null ? left is null && right is null : left.SequenceEqual(right, StringComparer.Ordinal);
    }

    // A file's newline or textdomain comment can belong to its changed source
    // revision just outside the tag. Admit only complete inert lines or whitespace.
    private static bool IsWriterRootTrivia(string text, int start, int end, CancellationToken token)
    {
        while (start < end)
        {
            if ((start & 4095) == 0) token.ThrowIfCancellationRequested();
            if (char.IsWhiteSpace(text[start])) { start++; continue; }
            if (start > 0 && text[start - 1] is not ('\r' or '\n') ||
                !text.AsSpan(start, end - start).StartsWith("#textdomain ", StringComparison.Ordinal)) return false;
            var newline = text.AsSpan(start).IndexOfAny('\r', '\n');
            start = newline < 0 ? text.Length : start + newline;
            if (start > end) return false;
        }
        return true;
    }
}
