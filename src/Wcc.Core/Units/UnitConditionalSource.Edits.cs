using System.Text;
using Wcc.Core.Wml;

namespace Wcc.Core.Units;

/// <summary>One successful edit through a selected unit-local preprocessor view.</summary>
public sealed class UnitConditionalEditReceipt
{
    internal UnitConditionalEditReceipt(string before,string after) => (Before,After) = (before,after);
    public string Before { get; }
    public string After { get; }
}

public sealed partial class UnitConditionalSource
{
    private sealed record Replacement(int Position, int Length, string Text);

    public bool TryApply(IReadOnlyDictionary<string,bool> choices, IReadOnlyDictionary<string,bool> editScope,
        string editedProjection, out string updatedUnit, out string? problem, out UnitConditionalEditReceipt? receipt)
    {
        receipt = null;
        if (!TryApply(choices,editScope,editedProjection,out updatedUnit,out problem)) return false;
        if (updatedUnit != _source) receipt = new(_source,updatedUnit);
        return true;
    }

    public bool TryApply(IReadOnlyDictionary<string, bool> choices, IReadOnlyDictionary<string, bool> editScope,
        string editedProjection, out string updatedUnit, out string? problem)
    {
        updatedUnit = _source;
        problem = Problem;
        if (problem is not null) return false;
        foreach (var (symbol, defined) in editScope)
        {
            if (!LiteralSymbol(symbol) || _locallyDefined.Contains(symbol) ||
                !choices.TryGetValue(symbol, out var selected) || selected != defined)
            {
                problem = "The edited condition does not match the selected preview.";
                return false;
            }
        }

        var physical = VisibleLines(choices, true);
        var before = Join(physical);
        var after = WmlLineDiff.PreserveLineEndings(before, editedProjection);
        if (before == after) return true;
        var oldLines = WmlAuthoredStructureScanner.SplitLines(before, CancellationToken.None);
        var newLines = WmlAuthoredStructureScanner.SplitLines(after, CancellationToken.None);
        if (oldLines.Count != physical.Count)
        {
            problem = "The unit's projected lines have no unique source mapping.";
            return false;
        }
        List<WmlLineDiff.Change> changes;
        try
        {
            changes = WmlLineDiff.ChangedLines(oldLines.Count, newLines.Count,
                (i,j) => Slice(before, oldLines[i]).SequenceEqual(Slice(after, newLines[j])),
                (_,_,_) => throw new InvalidOperationException()).ToList();
            changes = changes.SelectMany(SplitAdjacentAssignments).ToList();
            AlignChildBoundaries(changes,before,oldLines,after,newLines);
        }
        catch (InvalidOperationException)
        {
            problem = "This rewrite is too large to map individual conditional changes.";
            return false;
        }

        var edits = new List<Replacement>();
        UnitConditionalSource? editedSource = null;
        var oldDirectives = _syntax.Directives.Select(d => d.Line).ToHashSet();
        var newDirectives = after.Contains('#') ? (editedSource = Parse(after))._syntax.Directives.Select(d => d.Line).ToHashSet() : [];
        foreach (var change in changes)
        {
            var oldStart = change.BeforeStart;
            var oldEnd = change.BeforeEnd;
            var newStart = change.AfterStart;
            var newEnd = change.AfterEnd;
            if (Enumerable.Range(oldStart,oldEnd-oldStart).Any(i => oldDirectives.Contains(physical[i])) ||
                Enumerable.Range(newStart,newEnd-newStart).Any(newDirectives.Contains))
            {
                problem = "Edit preprocessor directives in the unit's source WML.";
                return false;
            }
            var position = oldStart == oldEnd ? InsertionLine(physical, oldStart, choices) : physical[oldStart];
            var end = oldStart == oldEnd ? position : physical[oldEnd - 1] + 1;
            var arm = position < _arms.Length ? _arms[position] : null;
            var inheritedGuards = MissingGuards(arm, editScope);
            if (newStart == newEnd && AmbiguousDeletion(before, oldLines, physical, oldStart, oldEnd, editScope))
            {
                problem = "Equal adjacent elements have different conditional owners. Edit the intended occurrence in WML.";
                return false;
            }
            if (inheritedGuards.Count > 0 && oldEnd > oldStart)
            {
                // Emit a conditional outside a multiline literal or brace invocation,
                // never inside its string/argument. Include its unchanged physical lines.
                while (oldStart > 0 && newStart > 0 && !_boundary[position])
                {
                    if (!Slice(before,oldLines[oldStart - 1]).SequenceEqual(Slice(after,newLines[newStart - 1]))) break;
                    position = physical[--oldStart];
                    newStart--;
                }
                while (oldEnd < physical.Count && newEnd < newLines.Count && !_boundary[end])
                {
                    if (!Slice(before,oldLines[oldEnd]).SequenceEqual(Slice(after,newLines[newEnd]))) break;
                    end = physical[oldEnd++] + 1;
                    newEnd++;
                }
            }
            if (end - position != oldEnd - oldStart || (inheritedGuards.Count > 0 &&
                (!_boundary[position] || !_boundary[end])) || InOpaqueArm(arm, choices))
            {
                problem = "This edit spans different conditional or macro owners. Edit the affected WML directly.";
                return false;
            }
            var replacement = after[Start(newLines,newStart,after.Length)..Start(newLines,newEnd,after.Length)];
            if (editScope.Count == 0 && oldStart == oldEnd && Symbols.Count > 0)
            {
                // The normal form may append several fields and children together.
                // Put new common root scalars before their existing overrides; leave
                // other settings and children at the form's requested insertion.
                var edited = editedSource ??= Parse(after);
                var atAnchor = new StringBuilder();
                for (var i = newStart; i < newEnd; i++)
                {
                    var endLine = i+1;
                    if (edited._rootKeys[i] is { })
                        while (endLine < newEnd && !edited._boundary[endLine]) endLine++;
                    var target = edited._rootKeys[i] is { } key && edited._boundary[endLine]
                        ? BeforeConditionalOverrides(position,key,choices) : position;
                    var segment = after.AsSpan(newLines[i].StartOffset,newLines[endLine-1].EndOffsetExclusive-newLines[i].StartOffset);
                    if (target == position) atAnchor.Append(segment);
                    else edits.Add(new(Start(_syntax.Lines,target,_source.Length),0,segment.ToString()));
                    i = endLine-1;
                }
                replacement = atAnchor.ToString();
            }
            var startOffset = Start(_syntax.Lines,position,_source.Length);
            var stopOffset = Start(_syntax.Lines,end,_source.Length);
            if (inheritedGuards.Count > 0)
            {
                var original = _source[startOffset..stopOffset];
                var nl = NearbyNewLine(position);
                if (startOffset > 0 && _source[startOffset-1] is not ('\n' or '\r') ||
                    !CompleteLines(replacement) || !CompleteLines(original) || Parse(replacement).Problem is not null ||
                    Parse(original).Problem is not null)
                {
                    problem = "A scoped change needs complete WML lines inside the unit.";
                    return false;
                }
                // One common literal assignment can serve every complementary
                // branch. Wesnoth takes the later assignment only when all
                // selected guards match. A subsequent Default edit therefore
                // still reaches the same common line from every other context.
                // A recall-cost override has a reset control, so keep its common fallback
                // available when a single newly authored override is removed as well.
                var sharedScalar = end == position+1 && newEnd == newStart+1 &&
                    _rootKeys[position] is { } key && AssignmentKey(replacement) == key &&
                    (inheritedGuards.Count > 1 || key == UnitRecallCostSource.Key) &&
                    original.IndexOfAny(['{','}']) < 0 && replacement.IndexOfAny(['{','}']) < 0;
                replacement = sharedScalar
                    ? original + Wrap(replacement,"",inheritedGuards,nl)
                    : Wrap(replacement, original, inheritedGuards, nl);
            }
            edits.Add(new(startOffset, stopOffset - startOffset, replacement));
        }
        var builder = new StringBuilder(_source);
        var next = _source.Length;
        foreach (var edit in edits.AsEnumerable().Reverse().OrderByDescending(e => e.Position))
        {
            if (edit.Position + edit.Length > next)
            {
                problem = "Two projected changes would edit the same physical lines.";
                return false;
            }
            builder.Remove(edit.Position, edit.Length).Insert(edit.Position, edit.Text);
            next = edit.Position;
        }
        var merged = builder.ToString();
        if (Parse(merged).Problem is { } invalid)
        {
            problem = invalid;
            return false;
        }
        updatedUnit = merged;
        return true;

        IEnumerable<WmlLineDiff.Change> SplitAdjacentAssignments(WmlLineDiff.Change change)
        {
            // A line diff groups adjacent changed scalars even when preprocessing
            // removed a directive between them. Pair each unchanged key with its
            // own physical assignment before deciding where a guard belongs.
            var old = change.BeforeStart;
            var edited = change.AfterStart;
            while (old < change.BeforeEnd && edited < change.AfterEnd)
            {
                var i = physical[old];
                var line = _syntax.Lines[i];
                var key = AssignmentKey(_syntax.MaskedText.AsSpan(line.StartOffset,line.ContentEndOffset-line.StartOffset));
                if (!_boundary[i] || !_boundary[i+1] || key is null || key != AssignmentKey(Slice(after,newLines[edited]))) break;
                yield return new(old,old+1,edited,edited+1);
                old++;
                edited++;
            }
            if (old < change.BeforeEnd || edited < change.AfterEnd)
                yield return new(old,change.BeforeEnd,edited,change.AfterEnd);
        }
    }

    // Equal closing lines of adjacent attacks (or opening lines in the opposite
    // direction) can anchor a text diff inside a sibling. Rotate such a hunk to
    // put the complete added/removed child, including its own tags, under the guard.
    private static void AlignChildBoundaries(List<WmlLineDiff.Change> changes, string before,
        IReadOnlyList<WmlPhysicalSourceLine> oldLines, string after, IReadOnlyList<WmlPhysicalSourceLine> newLines)
    {
        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            var adding = change.BeforeStart == change.BeforeEnd;
            if (!adding && change.AfterStart != change.AfterEnd) continue;
            var lines = adding ? newLines : oldLines;
            var text = adding ? after : before;
            var start = adding ? change.AfterStart : change.BeforeStart;
            var end = adding ? change.AfterEnd : change.BeforeEnd;
            var upper = index+1 == changes.Count ? lines.Count :
                adding ? changes[index+1].AfterStart : changes[index+1].BeforeStart;
            var lower = index == 0 ? 0 : adding ? changes[index-1].AfterEnd : changes[index-1].BeforeEnd;
            var delta = 0;
            while (end+delta < upper && IsTag(start+delta,true) &&
                Slice(text,lines[start+delta]).SequenceEqual(Slice(text,lines[end+delta]))) delta++;
            if (delta == 0)
                while (start+delta > lower && IsTag(end+delta-1,false) &&
                    Slice(text,lines[start+delta-1]).SequenceEqual(Slice(text,lines[end+delta-1]))) delta--;
            if (delta != 0)
                changes[index] = new(change.BeforeStart+delta,change.BeforeEnd+delta,change.AfterStart+delta,change.AfterEnd+delta);

            bool IsTag(int row,bool closing)
            {
                var s = Slice(text,lines[row]).Trim();
                return s.Length > 2 && s[0] == '[' && s[^1] == ']' && (s[1] == '/') == closing;
            }
        }
    }

    private bool AmbiguousDeletion(string before, IReadOnlyList<WmlPhysicalSourceLine> lines, IReadOnlyList<int> map,
        int first, int end, IReadOnlyDictionary<string,bool> scope)
    {
        var length = end-first;
        if (length == 0) return false;
        foreach (var other in new[]{first-length,end})
        {
            if (other < 0 || other+length > map.Count) continue;
            var identical = true;
            var differentOwner = false;
            for (var j = 0; j < length; j++)
            {
                if (!Slice(before,lines[first+j]).SequenceEqual(Slice(before,lines[other+j])))
                { identical = false; break; }
                var left = _arms[map[first+j]];
                var right = _arms[map[other+j]];
                if (!ReferenceEquals(left,right) && (HasUnselectedGuard(left) || HasUnselectedGuard(right)))
                    differentOwner = true;
            }
            if (identical && differentOwner) return true;
        }
        return false;

        bool HasUnselectedGuard(Arm? arm)
        {
            for (; arm is not null; arm = arm.Parent)
                if (arm.Guard.Symbol is not { } key || !scope.ContainsKey(key)) return true;
            return false;
        }
    }

    private int BeforeConditionalOverrides(int proposed, string key, IReadOnlyDictionary<string,bool> choices)
    {
        if (proposed < _arms.Length && _arms[proposed] is not null) return proposed;
        for (var i = 0; i < proposed; i++)
        {
            if (_rootKeys[i] != key || _arms[i] is not { } arm || Active(arm,choices)) continue;
            while (arm.Parent is { } parent) arm = parent;
            for (var j = i-1; j >= 0; j--)
                if (ReferenceEquals(_markers[j],arm.Guard) && _arms[j] is null) return j;
        }
        return proposed;
    }

    private int InsertionLine(IReadOnlyList<int> map, int slot, IReadOnlyDictionary<string,bool> choices)
    {
        var first = slot == 0 ? 0 : map[slot-1]+1;
        var last = slot == map.Count ? _arms.Length : map[slot];
        var best = last;
        var smallestDepth = int.MaxValue;
        for (var i = first; i <= last; i++)
        {
            var path = i < _arms.Length ? _arms[i] : null;
            if (!Active(path,choices)) continue;
            var depth = 0;
            for (; path is not null; path = path.Parent) depth++;
            if (depth < smallestDepth) { smallestDepth = depth; best = i; }
        }
        return best;
    }

    private static IReadOnlyList<KeyValuePair<string,bool>> MissingGuards(Arm? arm, IReadOnlyDictionary<string,bool> editScope)
    {
        var missing = new Dictionary<string,bool>(editScope, StringComparer.Ordinal);
        for (; arm is not null; arm = arm.Parent)
            if (arm.Guard.Symbol is { } symbol && missing.TryGetValue(symbol,out var expected) && expected == arm.Expected)
                missing.Remove(symbol);
        return missing.ToArray();
    }

    private string NearbyNewLine(int index)
    {
        for (var i = Math.Min(index,_syntax.Lines.Count-1); i >= 0; i--)
        {
            var line = _syntax.Lines[i];
            if (line.EndOffsetExclusive > line.ContentEndOffset) return _source[line.ContentEndOffset..line.EndOffsetExclusive];
        }
        return "\n";
    }

    private static string Wrap(string changed, string original, IReadOnlyList<KeyValuePair<string,bool>> guards, string nl)
    {
        var wml = new StringBuilder();
        foreach (var (name,defined) in guards)
            wml.Append(defined ? "#ifdef " : "#ifndef ").Append(name).Append(nl);
        wml.Append(changed);
        for (var i = 0; i < guards.Count; i++)
        {
            if (original.Length != 0) wml.Append("#else").Append(nl).Append(original);
            wml.Append("#endif").Append(nl);
        }
        return wml.ToString();
    }

    private static int Start(IReadOnlyList<WmlPhysicalSourceLine> lines, int index, int length) =>
        index < lines.Count ? lines[index].StartOffset : length;

    private static ReadOnlySpan<char> Slice(string text, WmlPhysicalSourceLine line) =>
        text.AsSpan(line.StartOffset,line.EndOffsetExclusive-line.StartOffset);

    private static bool CompleteLines(string text) => text.Length == 0 || text[^1] is '\r' or '\n';
}
