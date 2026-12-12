using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.Core.Scenarios;

internal static partial class WccScenarioFieldStaticReviewer
{
    // Once the authorized unit is masked, the parser sees a blank block between
    // two unchanged runs. Equal text, segment boundaries, origins and call
    // stacks in those runs imply equal owner structure and scalar histories.
    // Keep the ordinary comparison whenever either side cannot show that.
    private static bool HasIdenticalUnitSurroundings(WccUnitTypeUpdateEdit edit,
        PairedEvaluation original, PairedEvaluation candidate, PairedEvaluation oldMasked,
        string candidateMask, WccScenarioFieldSourceChange change)
    {
        var left = oldMasked.Evaluation;
        var right = candidate.Evaluation;
        if (!original.Evaluation.IsComplete || !candidate.Evaluation.IsComplete ||
            original.Projection.Diagnostics.Count != 0 || candidate.Projection.Diagnostics.Count != 0 ||
            left.Diagnostics.Count != 0 || right.Diagnostics.Count != 0 ||
            !TryGetBlankUnit(original, left.Text, edit.OriginalRange, out var oldStart, out var oldEnd) ||
            !TryGetBlankUnit(candidate, candidateMask, edit.CandidateRange, out var newStart, out var newEnd) ||
            oldStart != newStart || !left.Text.AsSpan(0, oldStart).SequenceEqual(candidateMask.AsSpan(0, newStart)) ||
            !left.Text.AsSpan(oldEnd).SequenceEqual(candidateMask.AsSpan(newEnd))) return false;

        if (!SameUnitSurroundingMappings(left.Segments, right.Segments, oldStart, oldEnd, newEnd, left.Text.Length - oldEnd,
                edit.OriginalSource.Path, change, original.CancellationToken)) return false;
        // Keep the writer's untracked output check, including normalization for
        // comments, quoted text and raw payload. Outside the blank standalone
        // tag the parser receives the same input and mapped assignment spans.
        using var output = candidate.Diagnostics?.Measure(WccSourceSavePhase.OutputComparison);
        candidate.Diagnostics?.Add(WccSourceSaveCount.OutputComparisons);
        var oldSpans = TrackedAssignmentSpans(oldMasked);
        var newSpans = new (int Start, int Length)[oldSpans.Length];
        for (var i = 0; i < oldSpans.Length; i++)
        {
            var span = oldSpans[i];
            if (span.Start + span.Length <= oldStart) newSpans[i] = span;
            else if (span.Start >= oldEnd) newSpans[i] = (span.Start + (newEnd - oldEnd), span.Length);
            else return false;
        }
        return !HasUntrackedOutputChange(left.Text, candidateMask, oldSpans, newSpans, candidate.Diagnostics);

    }

    private static bool SameUnitSurroundingMappings(IReadOnlyList<WmlStaticOutputSegment> left, IReadOnlyList<WmlStaticOutputSegment> right,
        int prefixLength, int oldEnd, int newEnd, int suffixLength, string editedPath, WccScenarioFieldSourceChange change,
        CancellationToken cancellationToken)
    {
        var frames = new HashSet<(IReadOnlyList<WmlStaticExpansionFrame>, IReadOnlyList<WmlStaticExpansionFrame>)>();
        return SameRun(0, 0, prefixLength) && SameRun(oldEnd, newEnd, suffixLength);

        bool SameRun(int aStart, int bStart, int length)
        {
            int ai = 0, bi = 0;
            while (length > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (ai < left.Count && left[ai].OutputOffset + left[ai].Text.Length <= aStart) ai++;
                while (bi < right.Count && right[bi].OutputOffset + right[bi].Text.Length <= bStart) bi++;
                if (ai == left.Count || bi == right.Count) return false;
                var a = left[ai];
                var b = right[bi];
                var cutA = aStart - a.OutputOffset;
                var cutB = bStart - b.OutputOffset;
                if (cutA < 0 || cutB < 0 || !Bounded(a) || !Bounded(b)) return false;
                var n = Math.Min(length, a.Text.Length - cutA);
                if (n != Math.Min(length, b.Text.Length - cutB)) return false;
                if (PathComparer.Equals(a.Origin.Source.Path, editedPath) ||
                    !ReferenceEquals(a.Origin.Source, b.Origin.Source) ||
                    a.Origin.StartOffset + cutA != b.Origin.StartOffset + cutB)
                {
                    var originA = new WmlStaticSourceRange(a.Origin.Source, a.Origin.StartOffset + cutA, n);
                    var originB = new WmlStaticSourceRange(b.Origin.Source, b.Origin.StartOffset + cutB, n);
                    if (originA.Source.IsAuthored != originB.Source.IsAuthored || !SameMappedRange(originA, originB, change) ||
                        !originA.Source.Text.AsSpan(originA.StartOffset, n).SequenceEqual(originB.Source.Text.AsSpan(originB.StartOffset, n)))
                        return false;
                }
                if (a.ExpansionStack.Count + b.ExpansionStack.Count != 0 &&
                    !frames.Contains((a.ExpansionStack, b.ExpansionStack)))
                {
                    if (!SameMappedFrames(a.ExpansionStack, b.ExpansionStack, change)) return false;
                    for (var i = 0; i < a.ExpansionStack.Count; i++)
                    {
                        var oldFrame = a.ExpansionStack[i];
                        var newFrame = b.ExpansionStack[i];
                        if (!SameParameters(oldFrame.RequiredParameters, newFrame.RequiredParameters) ||
                            !SameParameters(oldFrame.OptionalParameters, newFrame.OptionalParameters)) return false;
                    }
                    if (frames.Count < 131_072) frames.Add((a.ExpansionStack, b.ExpansionStack));
                }
                aStart += n;
                bStart += n;
                length -= n;
            }
            return true;
        }

        static bool Bounded(WmlStaticOutputSegment segment) =>
            segment.Origin.Length == segment.Text.Length && segment.Origin.StartOffset >= 0 &&
            segment.Origin.StartOffset <= segment.Origin.Source.Text.Length - segment.Origin.Length;
        static bool SameParameters(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
            ReferenceEquals(a, b) || a is not null && b is not null && a.SequenceEqual(b, StringComparer.Ordinal);
    }

    private static bool TryGetBlankUnit(PairedEvaluation original, string masked, WmlStaticSourceRange range,
        out int start, out int end)
    {
        start = end = 0;
        var owners = original.Projection.Owners.Where(owner => owner.TagName == "unit_type" && owner.OpeningOrigin is { } origin &&
            WccUnitTypeUpdatePlanner.InRange(origin, range)).Take(2).ToArray();
        if (owners.Length != 1 || owners[0] is not { IsAmended: false, OpeningOutputOffset: { } open,
            ClosingOutputOffset: { } close, ClosingOrigin: { } closing, Parent: { TagName: "units", Parent: null } } ||
            !WccUnitTypeUpdatePlanner.InRange(closing, range) || open < 0 || close < open || closing.Length <= 0 ||
            close > masked.Length - closing.Length) return false;
        start = open;
        end = close + closing.Length;
        // No string or scalar can straddle these complete, independently parsed tag lines.
        var lineStart = start;
        while (lineStart > 0 && masked[lineStart - 1] is ' ' or '\t') lineStart--;
        var lineEnd = end;
        while (lineEnd < masked.Length && masked[lineEnd] is ' ' or '\t') lineEnd++;
        return (lineStart == 0 || masked[lineStart - 1] is '\r' or '\n') &&
            (lineEnd == masked.Length || masked[lineEnd] is '\r' or '\n') &&
            masked.AsSpan(start, end - start).IndexOfAnyExcept(" \t\r\n") < 0;
    }
}
