using System.Text;

namespace Wcc.Core.Wml;

internal static class WmlLineDiff
{
    internal readonly record struct Change(int BeforeStart, int BeforeEnd, int AfterStart, int AfterEnd);

    internal static string PreserveLineEndings(string original, string rendered)
    {
        if (original == rendered) return original;
        var before = WmlAuthoredStructureScanner.SplitLines(original, CancellationToken.None);
        var after = WmlAuthoredStructureScanner.SplitLines(rendered, CancellationToken.None);
        bool Same(int i, int j) =>
            (before[i].ContentEndOffset == before[i].EndOffsetExclusive) == (after[j].ContentEndOffset == after[j].EndOffsetExclusive) &&
            original.AsSpan(before[i].StartOffset, before[i].ContentEndOffset - before[i].StartOffset)
                .SequenceEqual(rendered.AsSpan(after[j].StartOffset, after[j].ContentEndOffset - after[j].StartOffset));
        var changes = ChangedLines(before.Count, after.Count, Same, MatchLargeRewrite);
        if (changes.Count == 0) return original;
        var result = new StringBuilder(rendered.Length);
        var originalOffset = 0;
        foreach (var change in changes)
        {
            var start = change.BeforeStart < before.Count ? before[change.BeforeStart].StartOffset : original.Length;
            result.Append(original.AsSpan(originalOffset, start - originalOffset));
            for (var j = change.AfterStart; j < change.AfterEnd; j++)
            {
                var line = after[j];
                result.Append(rendered.AsSpan(line.StartOffset, line.ContentEndOffset - line.StartOffset));
                // In-place replacements keep their physical terminators. Inserted lines
                // use the unit's convention. EOF belongs to the rendered result.
                var i = change.BeforeStart + j - change.AfterStart;
                if (i < change.BeforeEnd && before[i].EndOffsetExclusive > before[i].ContentEndOffset &&
                    line.EndOffsetExclusive > line.ContentEndOffset)
                    result.Append(original.AsSpan(before[i].ContentEndOffset, before[i].EndOffsetExclusive - before[i].ContentEndOffset));
                else result.Append(rendered.AsSpan(line.ContentEndOffset, line.EndOffsetExclusive - line.ContentEndOffset));
            }
            originalOffset = change.BeforeEnd < before.Count ? before[change.BeforeEnd].StartOffset : original.Length;
        }
        return result.Append(original.AsSpan(originalOffset)).ToString();

        // A large rewrite still renders. Preserve the leading and trailing matches already
        // found by ChangedLines and anchor surviving internal lines in their source order.
        IEnumerable<(int Before, int After)> MatchLargeRewrite(int first, int oldEnd, int newEnd)
        {
            var positions = new Dictionary<(string Content, bool Terminated), Queue<int>>();
            for (var i = first; i < oldEnd; i++)
            {
                var key = Key(original, before[i]);
                if (!positions.TryGetValue(key, out var queue)) positions.Add(key, queue = new Queue<int>());
                queue.Enqueue(i);
            }
            var cursor = first;
            for (var j = first; j < newEnd; j++)
            {
                if (!positions.TryGetValue(Key(rendered, after[j]), out var queue)) continue;
                while (queue.TryPeek(out var earlier) && earlier < cursor) queue.Dequeue();
                if (!queue.TryDequeue(out var matched)) continue;
                yield return (matched, j);
                cursor = matched + 1;
            }

            static (string, bool) Key(string text, WmlPhysicalSourceLine line) =>
                (text[line.StartOffset..line.ContentEndOffset], line.EndOffsetExclusive > line.ContentEndOffset);
        }
    }

    // Compare physical source lines using the caller's equality rule. The result contains
    // disjoint, half-open ranges of line indices in the original and candidate.
    internal static IReadOnlyList<Change> ChangedLines(int beforeCount, int afterCount,
        Func<int, int, bool> equal, Func<int, int, int, IEnumerable<(int Before, int After)>> onLimit)
    {
        var first = 0;
        while (first < beforeCount && first < afterCount && equal(first, first)) first++;
        var oldEnd = beforeCount; var newEnd = afterCount;
        while (oldEnd > first && newEnd > first && equal(oldEnd - 1, newEnd - 1)) { oldEnd--; newEnd--; }
        var matches = FindMatches(first, oldEnd, newEnd, equal) ?? onLimit(first, oldEnd, newEnd);
        var hunks = new List<Change>(); var oldCursor = first; var newCursor = first;
        foreach (var match in matches)
        {
            AddHunk(match.Before, match.After);
            oldCursor = match.Before + 1; newCursor = match.After + 1;
        }
        AddHunk(oldEnd, newEnd);
        return hunks;

        void AddHunk(int oldBoundary, int newBoundary)
        {
            if (oldCursor == oldBoundary && newCursor == newBoundary) return;
            hunks.Add(new(oldCursor, oldBoundary, newCursor, newBoundary));
        }
    }

    private static List<(int Before, int After)>? FindMatches(int first, int oldEnd, int newEnd, Func<int, int, bool> equal)
    {
        var oldCount = oldEnd - first; var newCount = newEnd - first;
        var matches = new List<(int Before, int After)>();
        if (oldCount != 0 && newCount != 0)
        {
            // Myers' exact line matches avoid quadratic file-size storage. Bound both saved frontiers
            // and search work; a broad rewrite must fail honestly instead of widening its footprint.
            const int limit = 4 * 1024 * 1024;
            long work = 0;
            var trace = new List<int[]>();
            var found = false;
            for (var distance = 0; distance <= oldCount + newCount && !found; distance++)
            {
                work += 2L * distance + 1;
                if (work > limit) return null;
                var frontier = new int[2 * distance + 1];
                var previous = distance == 0 ? null : trace[^1];
                for (var diagonal = -distance; diagonal <= distance; diagonal += 2)
                {
                    var x = distance == 0 ? 0 : diagonal == -distance
                        || diagonal != distance && previous![diagonal + distance - 2] < previous![diagonal + distance]
                            ? previous![diagonal + distance] : previous![diagonal + distance - 2] + 1;
                    var y = x - diagonal;
                    while (x < oldCount && y < newCount)
                    {
                        if (++work > limit) return null;
                        if (!equal(first + x, first + y)) break;
                        x++; y++;
                    }
                    frontier[diagonal + distance] = x;
                    if (x == oldCount && y == newCount) { found = true; break; }
                }
                trace.Add(frontier);
            }
            if (!found) return null;
            var oldPosition = oldCount; var newPosition = newCount;
            for (var distance = trace.Count - 1; distance > 0; distance--)
            {
                var previous = trace[distance - 1]; var diagonal = oldPosition - newPosition;
                var previousDiagonal = diagonal == -distance
                    || diagonal != distance && previous[diagonal + distance - 2] < previous[diagonal + distance]
                        ? diagonal + 1 : diagonal - 1;
                var previousX = previous[previousDiagonal + distance - 1]; var previousY = previousX - previousDiagonal;
                while (oldPosition > previousX && newPosition > previousY)
                    matches.Add((first + --oldPosition, first + --newPosition));
                oldPosition = previousX; newPosition = previousY;
            }
            while (oldPosition > 0 && newPosition > 0)
                matches.Add((first + --oldPosition, first + --newPosition));
            matches.Reverse();
        }
        return matches;
    }
}
